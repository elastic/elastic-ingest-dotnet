// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Indices;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>Pull mode on a channel: a plain <see cref="IndexChannelOptions{TEvent}"/> without any mapping context.</summary>
public class IngestAllChannelTests
{
	private static TestDocument[] Documents(int n) =>
		Enumerable.Range(0, n).Select(i => new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) }).ToArray();

	private static IngestChannel<TestDocument> Channel(ScriptedTransport t, int batch, int concurrency = 1, int retries = 1, TimeSpan? lifetime = null, FakeTimeProvider time = null) =>
		new(new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			
			BufferOptions = new BufferOptions
			{
				OutboundBufferMaxSize = batch,
				ExportMaxConcurrency = concurrency,
				ExportMaxRetries = retries,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
				OutboundBufferMaxLifetime = lifetime ?? TimeSpan.FromSeconds(5),
				// every wait of the channel runs on a fake clock that only moves when the test moves it
				TimeProvider = time ?? new FakeTimeProvider()
			}
		});

	/// <summary>Awaits the work while moving the fake clock a step per turn, so backoffs and lifetimes elapse without waiting.</summary>
	private static async Task<T> Pump<T>(Task<T> work, FakeTimeProvider time, TimeSpan step, Func<bool> advance = null)
	{
		for (var i = 0; !work.IsCompleted; i++)
		{
			i.Should().BeLessThan(2_000_000, "the work neither finished nor timed out");
			if (advance is null || advance()) time.Advance(step);
			await Task.Yield();
		}
		return await work;
	}

	private static long[] Seconds(CapturedRequest r) =>
		r.Lines.Where((_, i) => i % 2 == 1)
			.Select(l => (long)(JsonDocument.Parse(l).RootElement.GetProperty("Timestamp").GetDateTimeOffset() - DateTimeOffset.UnixEpoch).TotalSeconds)
			.ToArray();

	private static async IAsyncEnumerable<T> Async<T>(IEnumerable<T> items, [EnumeratorCancellation] CancellationToken ct = default)
	{
		foreach (var item in items)
		{
			await Task.Yield();
			ct.ThrowIfCancellationRequested();
			yield return item;
		}
	}

	[Test]
	public async Task ExportsAFiniteSequenceInBatchesAndCompletesExactly()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		using var channel = Channel(t, batch: 10);
		var result = await channel.IngestAllAsync(Documents(25));

		result.Read.Should().Be(25);
		result.Batches.Should().Be(3);
		result.RetriesExhausted.Should().Be(0);
		t.Requests.Select(r => r.Lines.Length / 2).Should().Equal(10, 10, 5);
		channel.InflightEvents.Should().Be(0);
		channel.InflightExportOperations.Should().Be(0);
	}

	[Test]
	public async Task TheChannelStaysUsableForPushAndForMorePulls()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		// The one test here on the system clock: it needs the inbound reader's own timers to run against real threads, a fake clock
		// moved from the test either outruns those threads or never reaches them. Nothing asserts how long anything takes.
		using var channel = new IngestChannel<TestDocument>(new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			
			BufferOptions = new BufferOptions
			{
				OutboundBufferMaxSize = 5,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
				OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(50),
				TimeProvider = TimeProvider.System
			}
		});

		(await channel.IngestAllAsync(Documents(5))).Read.Should().Be(5);
		(await channel.IngestAllAsync(Documents(7))).Read.Should().Be(7);

		channel.TryWrite(new TestDocument()).Should().BeTrue("pulling never completes the inbound channel");
		// the result of the drain is asserted by IngestAllDrainTests, here only that the pushed document was sent
		_ = await channel.WaitForDrainAsync(TimeSpan.FromSeconds(5));
		t.Requests.Sum(r => r.Lines.Length / 2).Should().Be(5 + 7 + 1);
	}

	[Test]
	public async Task SingleConcurrencyPreservesSourceOrder()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		using var channel = Channel(t, batch: 7);
		await channel.IngestAllAsync(Documents(50), maxConcurrency: 1);

		t.Requests.SelectMany(Seconds).Should().Equal(Enumerable.Range(0, 50).Select(i => (long)i));
	}

	[Test]
	public async Task ConcurrencyIsBoundedByTheArgument()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		using var channel = Channel(t, batch: 2, concurrency: 8);
		var result = await channel.IngestAllAsync(Documents(100), maxConcurrency: 3);

		result.Batches.Should().Be(50);
		t.MaxInflight.Should().BeLessThanOrEqualTo(3);
		t.Requests.SelectMany(Seconds).OrderBy(s => s).Should().Equal(Enumerable.Range(0, 100).Select(i => (long)i));
	}

	[Test]
	public async Task AsyncSourcesAreSupported()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		using var channel = Channel(t, batch: 10);
		var result = await channel.IngestAllAsync(Async(Documents(23)));

		result.Read.Should().Be(23);
		result.Batches.Should().Be(3);
	}

	[Test]
	public async Task AStalledAsyncSourceDoesNotHoldAPartialBatchHostage()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		var time = new FakeTimeProvider();
		using var channel = Channel(t, batch: 100, lifetime: TimeSpan.FromSeconds(1), time: time);
		var requestsWhenSourceResumed = -1;

		async IAsyncEnumerable<TestDocument> Slow()
		{
			foreach (var d in Documents(3)) yield return d;
			await Task.Delay(TimeSpan.FromSeconds(2.5), time);
			requestsWhenSourceResumed = t.Requests.Count;
			yield return new TestDocument();
		}

		// the clock moves 100 ms per turn, and stops short of the source resuming until the flushed batch was sent
		var start = time.GetUtcNow();
		var result = await Pump(channel.IngestAllAsync(Slow()), time, TimeSpan.FromMilliseconds(100),
			() => t.Requests.Count > 0 || time.GetUtcNow() - start < TimeSpan.FromSeconds(1.5));

		requestsWhenSourceResumed.Should().Be(1, "the three waiting documents were flushed after the lifetime elapsed");
		t.Requests.Select(r => r.Lines.Length / 2).Should().Equal(3, 1);
		result.Read.Should().Be(4);
		result.Batches.Should().Be(2);
	}

	[Test]
	public async Task ItemsThatKeepFailingAreReportedAsRetriesExhausted()
	{
		var t = new ScriptedTransport((_, r) => ScriptedResponse.Items(Enumerable.Repeat(503, ScriptedTransport.CountOperations(r)).ToArray()));
		var time = new FakeTimeProvider();
		using var channel = Channel(t, batch: 5, retries: 2, time: time);
		var result = await Pump(channel.IngestAllAsync(Documents(10)), time, TimeSpan.FromMilliseconds(1));

		result.RetriesExhausted.Should().Be(10);
		t.Requests.Should().HaveCount(2 * 3);
	}

	[Test]
	public async Task RetriesOnlyTheFailedItemsOfABatch()
	{
		var t = new ScriptedTransport((attempt, r) => ScriptedResponse.Items(Enumerable.Range(0, ScriptedTransport.CountOperations(r))
			.Select(i => attempt == 0 && i == 1 ? 503 : 201).ToArray()));
		var time = new FakeTimeProvider();
		using var channel = Channel(t, batch: 4, retries: 2, time: time);
		var result = await Pump(channel.IngestAllAsync(Documents(4)), time, TimeSpan.FromMilliseconds(1));

		result.RetriesExhausted.Should().Be(0);
		t.Requests.Select(r => r.Lines.Length / 2).Should().Equal(4, 1);
		Seconds(t.Requests[1]).Should().Equal(1);
	}

	[Test]
	public async Task CancellationStopsReadingAndLeavesNothingInFlight()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		using var channel = Channel(t, batch: 10);
		using var cts = new CancellationTokenSource();

		IEnumerable<TestDocument> Source()
		{
			for (var i = 0; i < 1000; i++)
			{
				if (i == 25) cts.Cancel();
				yield return new TestDocument();
			}
		}

		var act = () => channel.IngestAllAsync(Source(), ctx: cts.Token);
		await act.Should().ThrowAsync<OperationCanceledException>();
		channel.InflightExportOperations.Should().Be(0);
		t.Requests.Sum(r => r.Lines.Length / 2).Should().BeLessThan(40);
	}

	[Test]
	public async Task MatchesAReferenceModelForRandomSequences()
	{
		await Gen.Select(Gen.Int[0, 150], Gen.Int[1, 20], Gen.Int[1, 4], Gen.Int[1, 4], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, channelConcurrency, pullConcurrency, useAsync) = x;
			var t = ScriptedTransport.AlwaysSucceeds();
			// a clock that stands still: a partial batch is only flushed early once it outlives OutboundBufferMaxLifetime, and a loaded
			// machine must not make that happen halfway through the model run
			using var channel = Channel(t, batch, channelConcurrency, time: new FakeTimeProvider());
			var docs = Documents(n);

			var result = useAsync
				? await channel.IngestAllAsync(Async(docs), pullConcurrency)
				: await channel.IngestAllAsync(docs, pullConcurrency);

			var effectiveBatch = channel.BatchExportSize;
			result.Read.Should().Be(n);
			result.Batches.Should().Be((n + effectiveBatch - 1) / effectiveBatch);
			result.RetriesExhausted.Should().Be(0);
			t.MaxInflight.Should().BeLessThanOrEqualTo(pullConcurrency);

			var sent = t.Requests.SelectMany(Seconds).ToArray();
			sent.OrderBy(s => s).Should().Equal(Enumerable.Range(0, n).Select(i => (long)i), "every item is exported exactly once");
			if (pullConcurrency == 1) sent.Should().Equal(Enumerable.Range(0, n).Select(i => (long)i), "one batch at a time keeps order");
		}, iter: 100);
	}
}
