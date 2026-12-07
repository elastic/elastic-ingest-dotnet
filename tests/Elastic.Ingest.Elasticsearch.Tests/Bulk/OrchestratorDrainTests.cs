// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Mapping;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// Finishing a sync deletes old documents or points aliases at the new index. Both are only right when every document of the
/// run reached Elasticsearch, so a drain that did not finish must stop the completion before it changes anything.
/// </summary>
public class OrchestratorDrainTests
{
	internal static ElasticsearchTypeContext Context(string writeTarget, string readAlias, string pattern) =>
		new(
			() => "{}", () => "{}", () => "{}", "test-hash", "settings-hash", "mappings-hash",
			new IndexStrategy { WriteTarget = writeTarget, DatePattern = "yyyy.MM.dd.HHmmss" },
			new SearchStrategy { ReadAlias = readAlias, Pattern = pattern },
			EntityTarget.Index,
			GetId: static obj => ((TestDocument)obj).Timestamp.ToString("o"),
			GetTimestamp: static obj => ((TestDocument)obj).Timestamp,
			MappedType: typeof(TestDocument),
			SetBatchIndexDate: static (_, _) => { },
			SetLastUpdated: static (_, _) => { },
			BatchIndexDateFieldName: "batch_index_date",
			LastUpdatedFieldName: "last_updated");

	internal static ScriptedResponse Answer(CapturedRequest r, Func<CapturedRequest, bool> slow) =>
		r.Path.EndsWith("_bulk", StringComparison.Ordinal)
			? ScriptedResponse.Items(Enumerable.Repeat(201, ScriptedTransport.CountOperations(r)).ToArray()).After(slow(r) ? BulkAnswerTime : TimeSpan.Zero)
			: r.Path.Contains("_tasks", StringComparison.Ordinal) ? ScriptedResponse.Raw("{\"completed\":true}")
			: r.Path.Contains("_delete_by_query", StringComparison.Ordinal) || r.Path.Contains("_reindex", StringComparison.Ordinal) ? ScriptedResponse.Raw("{\"task\":\"n:1\"}")
			: ScriptedResponse.Raw("{}");

	// a slow bulk request answers after this long on the fake clock, the drain gives up long before that. The completion registers its
	// drain timer on another thread while the test moves the clock in small steps, on a loaded machine many steps can pass before
	// the timer exists, so the margin is thousands of steps and not a few dozen.
	internal static readonly TimeSpan BulkAnswerTime = TimeSpan.FromHours(1);
	internal static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(2);

	// every bulk request takes a while to answer, everything else is answered at once
	internal static ScriptedTransport SlowBulk(TimeProvider time) => new((_, r) => Answer(r, _ => true), time);

	// only the bulk requests for the secondary index take a while to answer
	internal static ScriptedTransport SlowSecondaryBulk(TimeProvider time) =>
		new((_, r) => Answer(r, x => x.Path.Contains("secondary-docs", StringComparison.Ordinal)), time);

	// Runs CompleteAsync and moves the fake clock while a slow bulk request waits to answer: nothing before that point may use up the
	// drain budget, or the test would pass without the drain ever being asked to wait for the slow request.
	/// <param name="minBulks">
	/// How many bulk requests must have been sent before the slow ones are taken as answered. A write reaches each channel's export loop on its own
	/// thread: without this, a bulk that was not sent yet looks like no bulk, and a later completion finds it in flight with the clock moving.
	/// </param>
	internal static async Task<bool> CompleteWhenSlowBulkIsInFlight(
		Func<TimeSpan, Task<bool>> complete,
		ScriptedTransport t,
		FakeTimeProvider time,
		TimeSpan? budget = null,
		int minBulks = 0
	)
	{
		var completion = complete(budget ?? DrainBudget);
		for (var i = 0; !completion.IsCompleted; i++)
		{
			i.Should().BeLessThan(2_000_000, "the completion neither finished nor timed out");
			if (t.Delayed > 0)
				time.Advance(TimeSpan.FromMilliseconds(100));
			await Task.Yield();
		}
		var completed = await completion;
		// let the slow request answer, so that disposing the orchestrator does not wait for it
		for (var i = 0; t.Inflight > 0 || t.Delayed > 0 || i == 0 || t.Requests.Count(r => r.Path.Contains("_bulk", StringComparison.Ordinal)) < minBulks; i++)
		{
			i.Should().BeLessThan(2_000_000, "the slow request did not answer");
			time.Advance(BulkAnswerTime);
			await Task.Yield();
		}

		return completed;
	}

	internal static bool ChangesTheCluster(CapturedRequest r) =>
		r.Path.Contains("_delete_by_query", StringComparison.Ordinal)
		|| r.Path.Contains("_reindex", StringComparison.Ordinal)
		|| r.Path.Contains("_aliases", StringComparison.Ordinal);

	[Test]
	public async Task IncrementalCompleteChangesNothingWhenTheDrainDidNotFinish()
	{
		var time = new FakeTimeProvider();
		var t = SlowBulk(time);
		using var orchestrator = new IncrementalSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"))
		{
			ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
			ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
		};
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		for (var i = 0; i < 3; i++) orchestrator.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }).Should().BeTrue();
		var requestsBefore = t.Requests.Count;

		var completed = await CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time);

		completed.Should().BeFalse("the documents were still being written");
		t.Requests.Skip(requestsBefore).Where(ChangesTheCluster).Should().BeEmpty("nothing may be deleted or switched over while documents are in flight");
	}

	[Test]
	public async Task DeltaCompleteChangesNothingWhenTheDrainDidNotFinish()
	{
		var time = new FakeTimeProvider();
		var t = SlowBulk(time);
		using var orchestrator = new DeltaSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"))
		{
			ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
			ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
		};
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		for (var i = 0; i < 3; i++) orchestrator.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }).Should().BeTrue();
		var requestsBefore = t.Requests.Count;

		var completed = await CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time);

		completed.Should().BeFalse("the documents were still being written");
		t.Requests.Skip(requestsBefore).Where(ChangesTheCluster).Should().BeEmpty("no alias may point at an index that is still being filled");
	}

	[Test]
	public async Task IncrementalCompleteChangesNothingWhenOnlyTheSecondaryDrainDidNotFinish()
	{
		var time = new FakeTimeProvider();
		var t = SlowSecondaryBulk(time);
		using var orchestrator = new IncrementalSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"))
		{
			ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
			ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
		};
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		orchestrator.Strategy.Should().Be(IngestSyncStrategy.Multiplex);
		for (var i = 0; i < 3; i++) orchestrator.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }).Should().BeTrue();
		var requestsBefore = t.Requests.Count;

		var completed = await CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time);

		completed.Should().BeFalse("the secondary documents were still being written");
		t.Requests.Skip(requestsBefore).Where(ChangesTheCluster).Should().BeEmpty("the primary alias may not move before the secondary has drained");
	}

	[Test]
	public async Task DeltaCompleteChangesNothingWhenOnlyTheSecondaryDrainDidNotFinish()
	{
		var time = new FakeTimeProvider();
		var t = SlowSecondaryBulk(time);
		using var orchestrator = new DeltaSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"))
		{
			ConfigurePrimary = o => o.BufferOptions.TimeProvider = time,
			ConfigureSecondary = o => o.BufferOptions.TimeProvider = time
		};
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);
		orchestrator.Strategy.Should().Be(IngestSyncStrategy.Multiplex);
		for (var i = 0; i < 3; i++) orchestrator.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }).Should().BeTrue();
		var requestsBefore = t.Requests.Count;

		var completed = await CompleteWhenSlowBulkIsInFlight(wait => orchestrator.CompleteAsync(drainMaxWait: wait), t, time);

		completed.Should().BeFalse("the secondary documents were still being written");
		t.Requests.Skip(requestsBefore).Where(ChangesTheCluster).Should().BeEmpty("the primary alias may not move before the secondary has drained");
	}

	// 12. starting twice, and a start that failed halfway
	[Test]
	public async Task StartingTwiceThrowsInsteadOfLeakingTheFirstChannels()
	{
		var t = new ScriptedTransport((_, r) => ScriptedResponse.Raw("{}"));
		using var orchestrator = new IncrementalSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"));
		_ = await orchestrator.StartAsync(BootstrapMethod.Silent);

		var second = async () => await orchestrator.StartAsync(BootstrapMethod.Silent);

		await second.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already*");
	}

	[Test]
	public async Task AStartThatFailedHalfwayLeavesAnOrchestratorThatSaysItIsNotStarted()
	{
		// the primary channel gets created and bootstrapped, then looking for the secondary fails
		var t = new ScriptedTransport((_, r) => r.Path.Contains("secondary", StringComparison.Ordinal)
			? new ScriptedResponse(0, null, new InvalidOperationException("network down"))
			: ScriptedResponse.Raw("{}"));
		using var orchestrator = new IncrementalSyncOrchestrator<TestDocument>(t.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"));

		var start = async () => await orchestrator.StartAsync(BootstrapMethod.Silent);
		await start.Should().ThrowAsync<Exception>();

		var write = () => orchestrator.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch });
		write.Should().Throw<InvalidOperationException>().WithMessage("*StartAsync failed*", "not a NullReferenceException from a half built orchestrator");
	}

	// a channel runs a flush timer for as long as it lives and disposes it when it is disposed
	private sealed class LiveTimerCounter : FakeTimeProvider
	{
		private int _live;

		public int Live => Volatile.Read(ref _live);

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			_ = Interlocked.Increment(ref _live);
			return new CountedTimer(this, base.CreateTimer(callback, state, dueTime, period));
		}

		private sealed class CountedTimer(LiveTimerCounter owner, ITimer inner) : ITimer
		{
			private int _disposed;

			public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

			public void Dispose()
			{
				if (Interlocked.Exchange(ref _disposed, 1) == 0)
					_ = Interlocked.Decrement(ref owner._live);
				inner.Dispose();
			}

			public ValueTask DisposeAsync()
			{
				Dispose();
				return default;
			}
		}
	}

	[Test]
	public async Task AStartThatFailedHalfwayDisposesTheChannelsItCreated()
	{
		foreach (var delta in new[] { false, true })
		{
			var time = new LiveTimerCounter();
			var t = new ScriptedTransport((_, r) => r.Path.Contains("secondary", StringComparison.Ordinal)
				? new ScriptedResponse(0, null, new InvalidOperationException("network down"))
				: ScriptedResponse.Raw("{}"));
			var primary = Context("primary-docs", "primary-search", "primary-docs-*");
			var secondary = Context("secondary-docs", "secondary-search", "secondary-docs-*");
			ISyncOrchestrator<TestDocument> orchestrator = delta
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
			using var _ = orchestrator;

			var start = async () => await orchestrator.StartAsync(BootstrapMethod.Silent);
			await start.Should().ThrowAsync<Exception>();

			// the primary channel was running when the start failed: its timer is gone once the start cleaned up
			for (var i = 0; time.Live > 0; i++)
			{
				i.Should().BeLessThan(2_000_000, $"delta={delta}: the channels of the failed start are still running");
				await Task.Yield();
			}
		}
	}

	[Test]
	public async Task TheDeltaOrchestratorIsStartedOnceAndAFailedStartIsFinalToo()
	{
		var ok = new ScriptedTransport((_, _) => ScriptedResponse.Raw("{}"));
		using var started = new DeltaSyncOrchestrator<TestDocument>(ok.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"));
		_ = await started.StartAsync(BootstrapMethod.Silent);
		var again = async () => await started.StartAsync(BootstrapMethod.Silent);
		await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already*");

		var down = new ScriptedTransport((_, _) => new ScriptedResponse(0, null, new InvalidOperationException("network down")));
		using var failed = new DeltaSyncOrchestrator<TestDocument>(down.Transport,
			Context("primary-docs", "primary-search", "primary-docs-*"), Context("secondary-docs", "secondary-search", "secondary-docs-*"));
		var start = async () => await failed.StartAsync(BootstrapMethod.Silent);
		await start.Should().ThrowAsync<Exception>();
		var write = () => failed.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch });
		write.Should().Throw<InvalidOperationException>().WithMessage("*StartAsync failed*");
	}
}
