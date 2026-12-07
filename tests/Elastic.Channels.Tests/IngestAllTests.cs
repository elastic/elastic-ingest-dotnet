// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Elastic.Channels.Diagnostics;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>Pull mode on the generic channel, independent of any Elasticsearch specifics.</summary>
public class IngestAllTests
{
	private static IEnumerable<NoopBufferedChannel.NoopEvent> Events(int n) =>
		Enumerable.Range(0, n).Select(i => new NoopBufferedChannel.NoopEvent { Id = i });

	private static async IAsyncEnumerable<NoopBufferedChannel.NoopEvent> AsyncEvents(int n)
	{
		foreach (var e in Events(n))
		{
			await Task.Yield();
			yield return e;
		}
	}

	[Test]
	public async Task ExportsEveryBatchAndNothingIsLeftInFlight()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 10, ExportMaxConcurrency = 2 });
		var result = await channel.IngestAllAsync(Events(95));

		result.Read.Should().Be(95);
		result.Batches.Should().Be(10);
		channel.ExportedBuffers.Should().Be(10);
		channel.InflightExportOperations.Should().Be(0);
		channel.InflightEvents.Should().Be(0);
	}

	[Test]
	public async Task EmptySourcesCompleteImmediately()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 10 });
		(await channel.IngestAllAsync(Events(0))).Batches.Should().Be(0);
		(await channel.IngestAllAsync(AsyncEvents(0))).Batches.Should().Be(0);
		channel.ExportedBuffers.Should().Be(0);
	}

	[Test]
	public async Task ObservedConcurrencyNeverExceedsTheRequestedLimit()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 5, ExportMaxConcurrency = 8 }, observeConcurrency: true);
		await channel.IngestAllAsync(Events(60), maxConcurrency: 2);

		channel.ObservedConcurrency.Should().BeInRange(1, 2);
	}

	[Test]
	public async Task ASourceThatThrowsSurfacesTheErrorAndSettlesInflightWork()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 5, ExportMaxConcurrency = 2 });
		IEnumerable<NoopBufferedChannel.NoopEvent> Broken()
		{
			foreach (var e in Events(23)) yield return e;
			throw new InvalidOperationException("source failed");
		}

		var act = () => channel.IngestAllAsync(Broken());
		await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("source failed");
		channel.InflightExportOperations.Should().Be(0);
	}

	[Test]
	public async Task BatchesAndReadMatchTheModelForRandomShapes()
	{
		await Gen.Select(Gen.Int[0, 300], Gen.Int[1, 40], Gen.Int[1, 6], Gen.Int[1, 6], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, channelConcurrency, pullConcurrency, useAsync) = x;
			// the async path flushes a batch older than OutboundBufferMaxLifetime, so a stalled runner must not shift the expected batch count
			using var channel = new NoopBufferedChannel(new BufferOptions
			{
				OutboundBufferMaxSize = batch,
				ExportMaxConcurrency = channelConcurrency,
				OutboundBufferMaxLifetime = TimeSpan.FromHours(1)
			});

			var result = useAsync
				? await channel.IngestAllAsync(AsyncEvents(n), pullConcurrency)
				: await channel.IngestAllAsync(Events(n), pullConcurrency);

			var size = channel.BatchExportSize;
			result.Read.Should().Be(n);
			result.Batches.Should().Be((n + size - 1) / size);
			channel.ExportedBuffers.Should().Be(result.Batches);
			channel.InflightExportOperations.Should().Be(0);
		}, iter: 150);
	}

	private static IEnumerable<NoopBufferedChannel.NoopEvent> Faulty(int n, int failAt, Action<int> onItem)
	{
		for (var i = 0; i < n; i++)
		{
			onItem(i);
			if (i == failAt) throw new InvalidOperationException("source failed");
			yield return new NoopBufferedChannel.NoopEvent { Id = i };
		}
	}

	private static async IAsyncEnumerable<NoopBufferedChannel.NoopEvent> FaultyAsync(int n, int failAt, Action<int> onItem,
		[System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken ct = default)
	{
		foreach (var e in Faulty(n, failAt, onItem))
		{
			await Task.Yield();
			ct.ThrowIfCancellationRequested();
			yield return e;
		}
	}

	[Test]
	public async Task EveryPulledBatchArrayIsReturnedWhateverHappensToTheSource()
	{
		await Gen.Select(Gen.Int[0, 120], Gen.Int[1, 15], Gen.Int[1, 4], Gen.Int[-1, 120], Gen.Int[-1, 120], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, conc, failAt, cancelAt, useAsync) = x;
			var pool = new TrackingArrayPool<NoopBufferedChannel.NoopEvent>();
			using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = batch, ExportMaxConcurrency = conc });
			channel.PullPool = pool;
			using var cts = new System.Threading.CancellationTokenSource();
			void OnItem(int i) { if (i == cancelAt) cts.Cancel(); }

			try
			{
				if (useAsync) await channel.IngestAllAsync(FaultyAsync(n, failAt, OnItem), conc, cts.Token);
				else await channel.IngestAllAsync(Faulty(n, failAt, OnItem), conc, cts.Token);
			}
			catch (Exception)
			{
				// expected for failing or cancelled sources
			}

			pool.AssertBalanced();
			channel.InflightExportOperations.Should().Be(0);
		}, iter: 300);
	}
	[Test]
	public async Task CancellingTheCallCancelsTheExportsInFlight()
	{
		var cancelled = 0;
		var options = new NoopBufferedChannel.NoopChannelOptions
		{
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = 5, ExportMaxConcurrency = 2, ExportMaxRetries = 0 },
			TrackConcurrency = true,
			ExportExceptionCallback = e =>
			{
				if (e is OperationCanceledException)
					Interlocked.Increment(ref cancelled);
			}
		};
		using var channel = new NoopBufferedChannel(options);
		using var cts = new CancellationTokenSource();

		// each export waits 100ms for its token, the call is cancelled while the first two are in flight
		var run = Task.Run(() => channel.IngestAllAsync(Events(1_000), 2, cts.Token));
		// cancel once an export is in flight, not after a guessed delay: a slow machine starts its first export late
		var deadline = DateTime.UtcNow.AddSeconds(10);
		while (channel.InflightExportOperations == 0 && DateTime.UtcNow < deadline)
			await Task.Delay(1);
		cts.Cancel();

		var act = () => run;
		await act.Should().ThrowAsync<OperationCanceledException>();
		cancelled.Should().BeGreaterThan(0, "the token of the call has to reach the exports, not only the reading");
		channel.InflightExportOperations.Should().Be(0);
	}

	[Test]
	public async Task APulledRunFollowsTheTargetWhileAdaptiveConcurrencyHoldsTheChannelBack()
	{
		using var channel = new HoldBackChannel(failures: 4);
		// exports that throw are push back: the target goes to its minimum, and stays there (IncreaseAfter is out of reach)
		await channel.IngestAllAsync(Events(40), 1);
		channel.ExportConcurrencyTarget.Should().Be(1);

		await channel.IngestAllAsync(Events(80), 8);
		channel.Observed.Should().Be(1);
	}

	private sealed class HoldBackChannel : BufferedChannelBase<HoldBackChannel.Opts, NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>
	{
		private int _failuresLeft;
		private int _current;

		public HoldBackChannel(int failures) : base(new Opts
		{
			BufferOptions = new BufferOptions
			{
				OutboundBufferMaxSize = 10,
				ExportMaxConcurrency = 8,
				ExportMaxRetries = 0,
				AdaptiveConcurrency = new AdaptiveConcurrency { Min = 1, DecreaseCooldown = TimeSpan.Zero, DecreaseFactor = 0.1, IncreaseAfter = int.MaxValue }
			}
		}) => _failuresLeft = failures;

		public int Observed { get; private set; }

		public sealed class Opts : ChannelOptionsBase<NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>;

		protected override async Task<NoopBufferedChannel.NoopResponse> ExportAsync(ArraySegment<NoopBufferedChannel.NoopEvent> buffer, CancellationToken ctx = default)
		{
			if (Interlocked.Decrement(ref _failuresLeft) >= 0)
				throw new InvalidOperationException("push back");
			var now = Interlocked.Increment(ref _current);
			lock (this)
				Observed = Math.Max(Observed, now);
			await Task.Delay(20, ctx).ConfigureAwait(false);
			Interlocked.Decrement(ref _current);
			return new NoopBufferedChannel.NoopResponse();
		}
	}
	[Test]
	public async Task ProgressIsReportedAfterEveryBatchOneAtATimeAndEndsEqualToTheResult()
	{
		await Gen.Select(Gen.Int[0, 200], Gen.Int[1, 20], Gen.Int[1, 5], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, conc, useAsync) = x;
			using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = batch, ExportMaxConcurrency = conc });
			var seen = new List<IngestProgress>();
			var inside = 0;
			var overlapped = false;
			void OnProgress(IngestProgress p)
			{
				if (Interlocked.Increment(ref inside) > 1)
					overlapped = true;
				seen.Add(p);
				Thread.Sleep(0);
				Interlocked.Decrement(ref inside);
			}

			var result = useAsync
				? await channel.IngestAllAsync(AsyncEvents(n), conc, OnProgress)
				: await channel.IngestAllAsync(Events(n), conc, OnProgress);

			overlapped.Should().BeFalse();
			seen.Should().HaveCount((int)result.Batches);
			seen.Select(p => p.BatchesSettled).Should().Equal(Enumerable.Range(1, seen.Count).Select(i => (long)i));
			seen.Select(p => p.ItemsSettled).Should().BeInAscendingOrder();
			if (seen.Count > 0)
			{
				seen[^1].Read.Should().Be(result.Read);
				seen[^1].ItemsSettled.Should().Be(result.Read);
				seen[^1].Failed.Should().Be(result.RetriesExhausted);
			}
		}, iter: 100);
	}
	[Test]
	public async Task ProgressCountsTheItemsOfBatchesThatKeptFailingAsFailed()
	{
		using var channel = new FlakyChannel();
		var seen = new List<IngestProgress>();
		var result = await channel.IngestAllAsync(Events(100), 1, seen.Add);

		result.Batches.Should().Be(10);
		result.RetriesExhausted.Should().Be(50, "every second batch of ten throws");
		seen.Select(p => p.Failed).Should().Equal(0L, 10L, 10L, 20L, 20L, 30L, 30L, 40L, 40L, 50L);
		seen[^1].Succeeded.Should().Be(50);
	}

	private sealed class FlakyChannel : BufferedChannelBase<FlakyChannel.Opts, NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>
	{
		private int _calls;

		public FlakyChannel() : base(new Opts
		{
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = 10, ExportMaxConcurrency = 1, ExportMaxRetries = 0 }
		})
		{ }

		public sealed class Opts : ChannelOptionsBase<NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>;

		protected override Task<NoopBufferedChannel.NoopResponse> ExportAsync(ArraySegment<NoopBufferedChannel.NoopEvent> buffer, CancellationToken ctx = default) =>
			Interlocked.Increment(ref _calls) % 2 == 0
				? throw new InvalidOperationException("push back")
				: Task.FromResult(new NoopBufferedChannel.NoopResponse());
	}
	[Test]
	public async Task BatchesAreExportedInParallelNotOneAfterTheOtherOnTheReader()
	{
		// an export that blocks its thread, the way serializing a batch does before the export first waits: started on the thread that reads the
		// source, eight of them take eight times as long, on the thread pool four at a time they take two rounds
		using var channel = new BlockingChannel(TimeSpan.FromMilliseconds(150), concurrency: 4);
		var clock = System.Diagnostics.Stopwatch.StartNew();
		await channel.IngestAllAsync(Events(80), 4);
		clock.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(900), "eight blocking exports ran four at a time");
		channel.Calls.Should().Be(8);
	}

	private sealed class BlockingChannel : BufferedChannelBase<BlockingChannel.Opts, NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>
	{
		private readonly TimeSpan _block;
		private int _calls;

		public BlockingChannel(TimeSpan block, int concurrency) : base(new Opts
		{
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = 10, ExportMaxConcurrency = concurrency, ExportMaxRetries = 0 }
		}) => _block = block;

		public int Calls => Volatile.Read(ref _calls);

		public sealed class Opts : ChannelOptionsBase<NoopBufferedChannel.NoopEvent, NoopBufferedChannel.NoopResponse>;

		protected override Task<NoopBufferedChannel.NoopResponse> ExportAsync(ArraySegment<NoopBufferedChannel.NoopEvent> buffer, CancellationToken ctx = default)
		{
			_ = Interlocked.Increment(ref _calls);
			Thread.Sleep(_block);
			return Task.FromResult(new NoopBufferedChannel.NoopResponse());
		}
	}
}
