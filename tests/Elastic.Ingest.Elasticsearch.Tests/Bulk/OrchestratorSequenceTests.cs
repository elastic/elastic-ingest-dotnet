// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Mapping;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// Model tests of the sync orchestrators: what a run of writes and completions may do to the cluster, and which calls are allowed
/// when. Both orchestrators answer to the same model, so each property runs against both.
/// </summary>
public class OrchestratorSequenceTests
{
	private static ISyncOrchestrator<TestDocument> Create(bool delta, ScriptedTransport t, FakeTimeProvider time)
	{
		var primary = OrchestratorDrainTests.Context("primary-docs", "primary-search", "primary-docs-*");
		var secondary = OrchestratorDrainTests.Context("secondary-docs", "secondary-search", "secondary-docs-*");
		return delta
			? new DeltaSyncOrchestrator<TestDocument>(t.Transport, primary, secondary)
			{
				ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
				ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
			}
			: new IncrementalSyncOrchestrator<TestDocument>(t.Transport, primary, secondary)
			{
				ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
				ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
			};
	}

	private static TestDocument Doc(int i) => new() { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) };

	/// <summary>
	/// The model: a run completes exactly when every channel that receives documents drains in time. When it completes, every document
	/// was sent before the first alias moved. When it does not, the cluster was not changed at all.
	/// </summary>
	[Test]
	public async Task CompletionOnlyChangesTheClusterOnceEveryChannelDrained()
	{
		await Gen.Select(Gen.Bool, Gen.Bool, Gen.Bool, Gen.Int[1, 6]).SampleAsync(async x =>
		{
			var (delta, slowPrimary, slowSecondary, documents) = x;
			var time = new FakeTimeProvider();
			var t = new ScriptedTransport((_, r) => OrchestratorDrainTests.Answer(r, q =>
				(slowPrimary && q.Path.Contains("primary-docs", StringComparison.Ordinal)) || (slowSecondary && q.Path.Contains("secondary-docs", StringComparison.Ordinal))), time);
			using var orchestrator = Create(delta, t, time);
			_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
			for (var i = 0; i < documents; i++)
				orchestrator.TryWrite(Doc(i)).Should().BeTrue();
			var requestsBefore = t.Requests.Count;

			var completed = await OrchestratorDrainTests.CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time);

			var sent = t.Requests.Skip(requestsBefore).ToArray();
			completed.Should().Be(!slowPrimary && !slowSecondary, $"delta={delta} slowPrimary={slowPrimary} slowSecondary={slowSecondary}");
			if (!completed)
			{
				sent.Where(OrchestratorDrainTests.ChangesTheCluster).Should().BeEmpty("a run that did not drain changes nothing");
				return;
			}

			var firstAlias = Array.FindIndex(sent, OrchestratorDrainTests.ChangesTheCluster);
			firstAlias.Should().BeGreaterThanOrEqualTo(0, "a completed run switches the aliases");
			sent.Skip(firstAlias).Any(r => r.Path.EndsWith("_bulk", StringComparison.Ordinal)).Should().BeFalse("every document is sent before an alias moves");
			t.Requests.Where(r => r.Path.EndsWith("_bulk", StringComparison.Ordinal)).Sum(ScriptedTransport.CountOperations)
				.Should().Be(2 * documents, "Multiplex writes each document to both indices");
		}, iter: 24);
	}

	private enum Op { Start, Write, Complete }

	/// <summary>
	/// The model of the calls: writing or completing before the start throws, a second start throws, a write is accepted until the run
	/// completed, completing a second time throws, and nothing completes once the orchestrator is disposed.
	/// </summary>
	[Test]
	public async Task CallsFollowTheLifecycleModel()
	{
		await Gen.Select(Gen.Bool, Gen.Bool, Gen.OneOf(Op.Start, Op.Write, Op.Write, Op.Complete).List[1, 9]).SampleAsync(async x =>
		{
			var (delta, disposeAtEnd, ops) = x;
			var time = new FakeTimeProvider();
			var t = new ScriptedTransport((_, r) => OrchestratorDrainTests.Answer(r, _ => false), time);
			using var orchestrator = Create(delta, t, time);
			bool started = false, completed = false;
			var written = 0;
			foreach (var op in ops)
			{
				switch (op)
				{
					case Op.Start when started:
						await ((Func<Task>)(async () => await orchestrator.StartAsync(BootstrapMethod.Silent))).Should().ThrowAsync<InvalidOperationException>();
						break;
					case Op.Start:
						_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
						started = true;
						break;
					case Op.Write when !started:
						((Action)(() => orchestrator.TryWrite(Doc(written)))).Should().Throw<InvalidOperationException>();
						break;
					case Op.Write:
						orchestrator.TryWrite(Doc(written++)).Should().Be(!completed, "a completed run takes no more documents");
						break;
					case Op.Complete when !started:
						await ((Func<Task>)(async () => await orchestrator.CompleteAsync())).Should().ThrowAsync<InvalidOperationException>();
						break;
					case Op.Complete when completed:
						await ((Func<Task>)(async () => await orchestrator.CompleteAsync())).Should().ThrowAsync<InvalidOperationException>().WithMessage("*already succeeded*");
						break;
					case Op.Complete:
						(await orchestrator.CompleteAsync()).Should().BeTrue();
						completed = true;
						break;
				}
			}

			if (!disposeAtEnd)
				return;
			var requestsBefore = t.Requests.Count;
			orchestrator.Dispose();
			if (started)
			{
				await ((Func<Task>)(async () => await orchestrator.CompleteAsync())).Should().ThrowAsync<ObjectDisposedException>();
				orchestrator.TryWrite(Doc(written)).Should().BeFalse("the channels are closed");
			}
			else
			{
				await ((Func<Task>)(async () => await orchestrator.CompleteAsync())).Should().ThrowAsync<ObjectDisposedException>();
				((Action)(() => orchestrator.TryWrite(Doc(written)))).Should().Throw<InvalidOperationException>();
			}

			t.Requests.Skip(requestsBefore).Where(OrchestratorDrainTests.ChangesTheCluster).Should().BeEmpty("a disposed orchestrator switches no alias and deletes nothing");
		}, iter: 60);
	}

	[Test]
	public async Task ACompletionThatDidNotDrainCanBeRepeatedAndSucceedsOnce()
	{
		foreach (var delta in new[] { false, true })
		{
			var time = new FakeTimeProvider();
			var t = OrchestratorDrainTests.SlowBulk(time);
			using var orchestrator = Create(delta, t, time);
			_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
			orchestrator.TryWrite(Doc(0)).Should().BeTrue();

			// a fresh pair of indices is written directly: the document goes to both channels
			(await OrchestratorDrainTests.CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time, minBulks: 2)).Should().BeFalse();
			// the slow requests answered by now, the retry finds both channels drained
			(await OrchestratorDrainTests.CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time, minBulks: 2)).Should().BeTrue($"delta={delta}");

			await ((Func<Task>)(async () => await orchestrator.CompleteAsync())).Should().ThrowAsync<InvalidOperationException>();
			t.Requests.Count(r => r.Path.Contains("_aliases", StringComparison.Ordinal)).Should().BeGreaterThan(0);
		}
	}

	[Test]
	public async Task ACompletionThatRunsRefusesAnotherOne()
	{
		var time = new FakeTimeProvider();
		var t = OrchestratorDrainTests.SlowBulk(time);
		using var orchestrator = Create(false, t, time);
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		orchestrator.TryWrite(Doc(0)).Should().BeTrue();

		Task<bool> second = null!;
		var completed = await OrchestratorDrainTests.CompleteWhenSlowBulkIsInFlight(wait =>
		{
			var running = orchestrator.CompleteAsync(drainMaxWait: wait);
			second = orchestrator.CompleteAsync();
			return running;
		}, t, time, budget: OrchestratorDrainTests.BulkAnswerTime * 2);

		completed.Should().BeTrue("the slow request answered before the budget ran out");
		await ((Func<Task>)(async () => await second)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*already running*");
	}
}
