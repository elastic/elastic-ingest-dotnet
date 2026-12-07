// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Mapping;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>Loading a finite source through an orchestrator (docs/orchestration): every document reaches the channels, the aliases move only after the drain, a failed or cancelled read changes nothing.</summary>
public class OrchestratorPullProperties
{
	private static ISyncOrchestrator<TestDocument> Create(bool delta, ScriptedTransport t)
	{
		var primary = OrchestratorDrainTests.Context("primary-docs", "primary-search", "primary-docs-*");
		var secondary = OrchestratorDrainTests.Context("secondary-docs", "secondary-search", "secondary-docs-*");
		return delta
			? new DeltaSyncOrchestrator<TestDocument>(t.Transport, primary, secondary)
			: new IncrementalSyncOrchestrator<TestDocument>(t.Transport, primary, secondary);
	}

	private static TestDocument Doc(int i) => new() { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) };

	private static ScriptedTransport Transport() => new((_, r) => OrchestratorDrainTests.Answer(r, _ => false));

	private static IEnumerable<TestDocument> Source(int n, int failAt, int cancelAt, CancellationTokenSource cts)
	{
		for (var i = 0; i < n; i++)
		{
			if (i == cancelAt)
				cts.Cancel();
			if (i == failAt)
				throw new InvalidOperationException("source");
			yield return Doc(i);
		}
	}

	private static async IAsyncEnumerable<TestDocument> AsyncSource(int n, int failAt, int cancelAt, CancellationTokenSource cts, [EnumeratorCancellation] CancellationToken ct = default)
	{
		foreach (var d in Source(n, failAt, cancelAt, cts))
		{
			await Task.Yield();
			ct.ThrowIfCancellationRequested();
			yield return d;
		}
	}

	private static int ChangesOf(ScriptedTransport t) => t.Requests.Count(OrchestratorDrainTests.ChangesTheCluster);

	private static int BulkOperations(ScriptedTransport t) =>
		t.Requests.Where(r => r.Path.EndsWith("_bulk", StringComparison.Ordinal)).Sum(ScriptedTransport.CountOperations);

	[Test]
	public async Task EveryDocumentIsWrittenAndTheAliasesMoveAfterTheLastOne()
	{
		await Gen.Select(Gen.Bool, Gen.Bool, Gen.Int[0, 40]).SampleAsync(async x =>
		{
			var (delta, useAsync, n) = x;
			var t = Transport();
			using var orchestrator = Create(delta, t);
			using var cts = new CancellationTokenSource();

			var result = useAsync
				? await orchestrator.IngestAllAsync(AsyncSource(n, -1, -1, cts), BootstrapMethod.Silent)
				: await orchestrator.IngestAllAsync(Source(n, -1, -1, cts), BootstrapMethod.Silent);

			result.Read.Should().Be(n);
			result.Completed.Should().BeTrue();
			result.Context.Should().NotBeNull();
			if (n == 0)
				return;
			BulkOperations(t).Should().Be(2 * n, "each document goes to both indices");
			var requests = t.Requests.ToList();
			var firstChange = requests.FindIndex(OrchestratorDrainTests.ChangesTheCluster);
			firstChange.Should().BeGreaterThanOrEqualTo(0);
			requests.Skip(firstChange).Any(r => r.Path.EndsWith("_bulk", StringComparison.Ordinal)).Should().BeFalse("every document is sent before an alias moves");
		}, iter: 24);
	}

	[Test]
	public async Task AFailedOrCancelledReadChangesNothingAndNothingIsCompleted()
	{
		await Gen.Select(Gen.Bool, Gen.Bool, Gen.Int[1, 40], Gen.Int[0, 39], Gen.Bool).SampleAsync(async x =>
		{
			var (delta, useAsync, n, at, cancel) = x;
			var baseline = Transport();
			using (var start = Create(delta, baseline))
				_ = await start.StartAsync(BootstrapMethod.Silent);

			var t = Transport();
			using var orchestrator = Create(delta, t);
			using var cts = new CancellationTokenSource();
			var failAt = cancel ? -1 : at;
			var cancelAt = cancel ? at : -1;

			Exception? thrown = null;
			try
			{
				_ = useAsync
					? await orchestrator.IngestAllAsync(AsyncSource(n, failAt, cancelAt, cts), BootstrapMethod.Silent, ctx: cts.Token)
					: await orchestrator.IngestAllAsync(Source(n, failAt, cancelAt, cts), BootstrapMethod.Silent, ctx: cts.Token);
			}
			catch (Exception e)
			{
				thrown = e;
			}

			if (at >= n)
			{
				thrown.Should().BeNull();
				return;
			}
			thrown.Should().NotBeNull();
			(cancel ? thrown is OperationCanceledException : thrown is InvalidOperationException).Should().BeTrue();
			ChangesOf(t).Should().Be(ChangesOf(baseline), "the aliases stay where they were");
			var again = () => orchestrator.CompleteAsync();
			// the run was not completed, so the caller can still decide: completing it is allowed, and only then do the aliases move
			(await again()).Should().BeTrue();
			ChangesOf(t).Should().BeGreaterThan(ChangesOf(baseline));
		}, iter: 24);
	}

	[Test]
	public async Task AnOrchestratorThatWasStartedAlreadyIsRefused()
	{
		var t = Transport();
		using var orchestrator = Create(delta: false, t);
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		_ = await orchestrator.CompleteAsync();

		var act = () => orchestrator.IngestAllAsync(new[] { Doc(1) }, BootstrapMethod.Silent);
		await act.Should().ThrowAsync<InvalidOperationException>();
	}
	[Test]
	public async Task AnOrchestratorThatStopsAcceptingFailsTheReadInsteadOfLosingDocuments()
	{
		var t = Transport();
		var orchestrator = Create(delta: false, t);
		IEnumerable<TestDocument> Closing()
		{
			yield return Doc(0);
			// the channels are closed under the read, the way a failed run or a dispose from another thread would
			orchestrator.Dispose();
			yield return Doc(1);
			yield return Doc(2);
		}

		var act = () => orchestrator.IngestAllAsync(Closing(), BootstrapMethod.Silent);
		var thrown = await act.Should().ThrowAsync<Exception>();
		thrown.Which.Should().Match<Exception>(e => e is InvalidOperationException || e is ObjectDisposedException);
		t.Requests.Count(OrchestratorDrainTests.ChangesTheCluster).Should().Be(0);
	}
	[Test]
	public async Task ARefusedWriteFailsTheReadAndCompletesNothing()
	{
		var fake = new RefusingOrchestrator(acceptFirst: 2);
		var act = () => fake.IngestAllAsync(Enumerable.Range(0, 5).Select(Doc), BootstrapMethod.Silent);
		await act.Should().ThrowAsync<InvalidOperationException>();
		fake.Completed.Should().BeFalse();
		fake.Writes.Should().Be(3, "the read stops at the first refusal");
	}

	private sealed class RefusingOrchestrator(int acceptFirst) : ISyncOrchestrator<TestDocument>
	{
		public bool Completed { get; private set; }
		public int Writes { get; private set; }
		public Elastic.Channels.Diagnostics.IChannelDiagnosticsListener? DiagnosticsListener => null;
		public DateTimeOffset BatchTimestamp => DateTimeOffset.UnixEpoch;
		public IngestSyncStrategy Strategy => default;
		public Task<ISyncOrchestratorContext> StartAsync(BootstrapMethod method, CancellationToken ctx = default) => Task.FromResult<ISyncOrchestratorContext>(null!);
		public Task<bool> CompleteAsync(TimeSpan? drainMaxWait = null, CancellationToken ctx = default)
		{
			Completed = true;
			return Task.FromResult(true);
		}
		public ISyncOrchestrator<TestDocument> AddPreBootstrapTask(Func<Elastic.Transport.ITransport, CancellationToken, Task> task) => this;
		public bool TryWrite(TestDocument item) => true;
		public bool TryWriteMany(IEnumerable<TestDocument> events) => true;
		public Task<bool> WaitToWriteAsync(TestDocument item, CancellationToken ctx = default) => Task.FromResult(++Writes <= acceptFirst);
		public Task<bool> WaitToWriteManyAsync(IEnumerable<TestDocument> events, CancellationToken ctx = default) => Task.FromResult(true);
		public void Dispose() { }
	}
}
