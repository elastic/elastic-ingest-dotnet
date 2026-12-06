// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// The metrics of a channel against the model in "Metrics" of docs/architecture/channel-lifecycle.md: the counters add up to what the
/// lifecycle says happened to every item, the gauges return to zero, and the same scenarios the lifecycle properties use give the numbers
/// their retry plans and scripts imply. Each scenario has its own channel name, so measurements of other tests never mix in.
/// </summary>
[NotInParallel]
public class ChannelMetricsProperties
{
	private static string Name() => "metrics-" + Guid.NewGuid().ToString("N");

	private static ScriptedOptions Metered(string name, int inbound, int outbound, int concurrency, int maxRetries, Action<ScriptedOptions>? configure = null, TimeProvider? time = null) =>
		ScriptedChannel.Opts(inbound, outbound, concurrency, maxRetries, lifetime: TimeSpan.FromHours(1), time: time, configure: o =>
		{
			o.EnableMetrics = true;
			o.MetricsName = name;
			configure?.Invoke(o);
		});

	private static double Ended(MetricsRecorder m, string end) => m.Sum("elastic.channels.items.ended", ("end", end));

	private static double EndedTotal(MetricsRecorder m) => m.Sum("elastic.channels.items.ended");

	/// <summary>The invariant that holds whenever the channel is quiet: what was published and has not ended is pending.</summary>
	private static void PublishedMinusEndedIsPending(MetricsRecorder m) =>
		(m.Sum("elastic.channels.items.published") - EndedTotal(m)).Should().Be(m.Observe("elastic.channels.items.pending"));

	/// <summary>
	/// The retry plan of <see cref="ChannelModelProperties"/>: an item that is retried <c>p</c> times is delivered on attempt <c>p + 1</c> when that is within
	/// the budget (<c>ExportMaxRetries + 1</c> attempts) and exhausted otherwise. So the items that end exported are those with a plan of at most the budget,
	/// the others end exhausted, and the items sent again are the sum over items of the retries they asked for within the budget.
	/// </summary>
	[Test]
	public async Task TheCountersAddUpToWhatTheRetryPlanImplies()
	{
		var scenarios = Gen.Select(Gen.Int[0, 40], Gen.Int[5, 60], Gen.Int[1, 12], Gen.Int[1, 3], Gen.Int[0, 3], Gen.Int[0, 5].Array[40]);
		await scenarios.SampleAsync(async x =>
		{
			var (n, inbound, outbound, concurrency, maxRetries, plan) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var attempts = new ConcurrentDictionary<int, int>();
			using var channel = new ScriptedChannel(Metered(name, inbound, outbound, concurrency, maxRetries), (_, buffer, _) =>
			{
				var retry = new HashSet<int>();
				foreach (var item in buffer)
				{
					var attempt = attempts.AddOrUpdate(item.Id, 0, (_, seen) => seen + 1);
					if (attempt < plan[item.Id]) retry.Add(item.Id);
				}
				return Task.FromResult(new Response { Retry = retry });
			});

			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			var ids = Enumerable.Range(0, n).ToArray();
			metrics.Sum("elastic.channels.items.published").Should().Be(n);
			metrics.Sum("elastic.channels.items.publish.failed").Should().Be(0);
			Ended(metrics, "exported").Should().Be(ids.Count(id => plan[id] <= maxRetries), "an item ends exported when its retries fit the budget");
			Ended(metrics, "exhausted").Should().Be(ids.Count(id => plan[id] > maxRetries), "an item ends exhausted when they do not");
			Ended(metrics, "dropped").Should().Be(0);
			Ended(metrics, "abandoned").Should().Be(0);
			metrics.Sum("elastic.channels.items.retried").Should().Be(ids.Sum(id => Math.Min(plan[id], maxRetries)), "an item is sent again once per retry it asks for within the budget");

			var calls = channel.Calls.ToArray();
			(metrics.Sum("elastic.channels.exports", ("outcome", "response")) + metrics.Sum("elastic.channels.exports", ("outcome", "exception")))
				.Should().Be(calls.Length, "one measurement per call of the export");
			metrics.Sum("elastic.channels.exports", ("outcome", "exception")).Should().Be(0);
			metrics.Sum("elastic.channels.export.items").Should().Be(calls.Sum(c => c.Ids.Length), "the items per call add up to the items passed to the export");
			metrics.Count("elastic.channels.export.duration").Should().Be(calls.Length);

			PublishedMinusEndedIsPending(metrics);
			metrics.Observe("elastic.channels.items.pending").Should().Be(0, "a drained channel has nothing pending");
			metrics.Observe("elastic.channels.exports.inflight").Should().Be(0);
		}, iter: 40);
	}

	/// <summary>
	/// Whole batches that succeed, ask to be retried or throw, replayed by the model of <see cref="ChannelModelProperties"/>: an exception is an attempt
	/// of the budget when the caller says it is safe to retry, and ends the batch when not. Every call is one measurement of <c>exports</c>, tagged
	/// with how it ended, and a batch still pending after its last attempt is exhausted.
	/// </summary>
	[Test]
	public async Task EveryCallOfTheExportIsCountedWithItsOutcomeWhateverItDoes()
	{
		var scenarios = Gen.Select(Gen.Int[1, 40], Gen.Int[5, 60], Gen.Int[1, 12], Gen.Int[0, 3], Gen.Enum<ChannelModelProperties.Outcome>().Array[60], Gen.Bool);
		await scenarios.SampleAsync(async x =>
		{
			var (n, inbound, outbound, maxRetries, script, retryOnException) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var options = Metered(name, inbound, outbound, 1, maxRetries, o => o.BufferOptions.ExportRetryOnException = _ => retryOnException);
			using var channel = new ScriptedChannel(options, (call, _, _) => script[(call - 1) % script.Length] switch
			{
				ChannelModelProperties.Outcome.Throw => throw new InvalidOperationException("scripted"),
				ChannelModelProperties.Outcome.RetryWhole => Task.FromResult(new Response { RetryWhole = true }),
				_ => Task.FromResult(new Response())
			});

			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			// replay, as the lifecycle property does
			var size = channel.BatchExportSize;
			var call = 0;
			var thrown = 0;
			var responded = 0;
			double exported = 0, exhausted = 0, retried = 0;
			for (var start = 0; start < n; start += size)
			{
				var count = Math.Min(size, n - start);
				var done = false;
				for (var attempt = 0; attempt <= maxRetries && !done; attempt++)
				{
					var outcome = script[call++ % script.Length];
					if (outcome == ChannelModelProperties.Outcome.Throw) thrown++; else responded++;
					if (outcome == ChannelModelProperties.Outcome.Ok) { exported += count; done = true; }
					else if (outcome == ChannelModelProperties.Outcome.Throw && !retryOnException) break;
					else if (attempt < maxRetries) retried += count;
				}
				if (!done) exhausted += count;
			}

			metrics.Sum("elastic.channels.exports", ("outcome", "exception")).Should().Be(thrown);
			metrics.Sum("elastic.channels.exports", ("outcome", "response")).Should().Be(responded);
			Ended(metrics, "exported").Should().Be(exported);
			Ended(metrics, "exhausted").Should().Be(exhausted);
			metrics.Sum("elastic.channels.items.retried").Should().Be(retried);
			Ended(metrics, "abandoned").Should().Be(0);
			PublishedMinusEndedIsPending(metrics);
		}, iter: 40);
	}

	/// <summary>
	/// A full inbound channel that drops items: every item the channel accepted is published, and ends exported or dropped, never both and never neither.
	/// </summary>
	[Test]
	public async Task DroppedItemsEndAsDroppedAndTheRestAsExported()
	{
		var modes = new[] { BoundedChannelFullMode.DropOldest, BoundedChannelFullMode.DropNewest, BoundedChannelFullMode.DropWrite };
		var scenarios = Gen.Select(Gen.Int[1, 200], Gen.Int[2, 30], Gen.Int[1, 10], Gen.Int[0, 2].Select(i => modes[i]));
		await scenarios.SampleAsync(async x =>
		{
			var (n, inbound, outbound, mode) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var dropped = new ConcurrentBag<int>();
			var accepted = 0;
			var options = Metered(name, inbound, outbound, 1, 3, o =>
			{
				o.BufferOptions.BoundedChannelFullMode = mode;
				o.BufferOptions.OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(20);
				o.BufferItemDropped = item => dropped.Add(item.Id);
			});
			using var channel = new ScriptedChannel(options, async (_, _, ct) => { await Task.Delay(1, ct).ConfigureAwait(false); return new Response(); });

			for (var i = 0; i < n; i++)
				if (channel.TryWrite(new Item(i)))
					accepted++;
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			metrics.Sum("elastic.channels.items.published").Should().Be(accepted);
			Ended(metrics, "dropped").Should().Be(dropped.Count, "one measurement per item the channel dropped");
			Ended(metrics, "exported").Should().Be(channel.SeenByCompletedExports().Length);
			EndedTotal(metrics).Should().Be(accepted, "every accepted item reached exactly one end");
			PublishedMinusEndedIsPending(metrics);
		}, iter: 40);
	}

	/// <summary>
	/// A write after the channel was completed is not accepted: it is counted as a failed publish and never as published, and it leaves nothing pending.
	/// </summary>
	[Test]
	public async Task AWriteThatIsNotAcceptedIsCountedAsFailedAndNeverPending()
	{
		await Gen.Select(Gen.Int[0, 20], Gen.Int[1, 20]).SampleAsync(async x =>
		{
			var (before, after) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			using var channel = new ScriptedChannel(Metered(name, 100, 5, 1, 0));
			for (var i = 0; i < before; i++)
				channel.TryWrite(new Item(i)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			for (var i = 0; i < after; i++)
			{
				channel.TryWrite(new Item(1000 + i)).Should().BeFalse("the channel is completed");
				(await channel.WaitToWriteAsync(new Item(2000 + i)).ConfigureAwait(false)).Should().BeFalse();
			}

			metrics.Sum("elastic.channels.items.published").Should().Be(before);
			metrics.Sum("elastic.channels.items.publish.failed").Should().Be(after * 2);
			Ended(metrics, "exported").Should().Be(before);
			metrics.Observe("elastic.channels.items.pending").Should().Be(0);
		}, iter: 30);
	}

	/// <summary>
	/// The number of exports running is read from inside the export, as a collector would read it at that moment: it is at least this export
	/// and never more than the concurrency of the channel.
	/// </summary>
	[Test]
	public async Task ExportsInflightStaysBetweenOneAndTheConcurrencyWhileExportsRun()
	{
		await Gen.Select(Gen.Int[1, 60], Gen.Int[1, 8], Gen.Int[1, 5]).SampleAsync(async x =>
		{
			var (n, outbound, concurrency) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var seen = new ConcurrentQueue<double>();
			using var channel = new ScriptedChannel(Metered(name, 100, outbound, concurrency, 0), async (_, _, _) =>
			{
				seen.Enqueue(metrics.Observe("elastic.channels.exports.inflight"));
				await Task.Yield();
				return new Response();
			});
			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			seen.Should().NotBeEmpty();
			seen.Should().OnlyContain(v => v >= 1 && v <= channel.MaxConcurrency, "an export that is running is counted, and no more run than the channel allows");
			metrics.Observe("elastic.channels.exports.inflight").Should().Be(0);
		}, iter: 40);
	}

	/// <summary>
	/// While an export holds a buffer, every item of it is pending and published, none has ended, and one export is running. The numbers are read from
	/// inside the export, which is held until they are taken, so nothing moves while they are read.
	/// </summary>
	[Test]
	public async Task PendingCountsTheItemsAnExportIsHolding()
	{
		await Gen.Int[1, 12].SampleAsync(async n =>
		{
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var inside = new TaskCompletionSource<(double Pending, double Inflight, double Ended)>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = new ScriptedChannel(Metered(name, 100, n, 1, 0), async (_, _, _) =>
			{
				_ = inside.TrySetResult((metrics.Observe("elastic.channels.items.pending"), metrics.Observe("elastic.channels.exports.inflight"),
					EndedTotal(metrics)));
				await release.Task.ConfigureAwait(false);
				return new Response();
			});
			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();

			var seen = await inside.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
			seen.Pending.Should().Be(n, "the export holds every item, and none of them has ended");
			seen.Inflight.Should().Be(1);
			seen.Ended.Should().Be(0);

			release.SetResult(true);
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();
			metrics.Observe("elastic.channels.items.pending").Should().Be(0);
			Ended(metrics, "exported").Should().Be(n);
			// Published is counted once the write returned, which can be after the write that fills a buffer has started its export, so only a quiet channel is exact.
			metrics.Sum("elastic.channels.items.published").Should().Be(n);
		}, iter: 20);
	}

	/// <summary>
	/// An export is measured on the clock of the channel: with one worker, the durations add up to the time each export took, which the test moves itself.
	/// </summary>
	[Test]
	public async Task ExportDurationIsWhatTheExportTookOnTheClockOfTheChannel()
	{
		await Gen.Select(Gen.Int[1, 8], Gen.Int[1, 500].Array[1, 6]).SampleAsync(async x =>
		{
			var (size, millis) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var time = new FakeTimeProvider();
			using var channel = new ScriptedChannel(Metered(name, 1000, size, 1, 0, time: time), (call, _, _) =>
			{
				time.Advance(TimeSpan.FromMilliseconds(millis[call - 1]));
				return Task.FromResult(new Response());
			});
			for (var i = 0; i < size * millis.Length; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			metrics.Count("elastic.channels.export.duration").Should().Be(millis.Length);
			metrics.Sum("elastic.channels.export.duration").Should().BeApproximately(millis.Sum() / 1000.0, 1e-6);
			metrics.Count("elastic.channels.buffer.duration").Should().Be(millis.Length, "one measurement per buffer");
		}, iter: 30);
	}

	/// <summary>
	/// Items whose export is cut short are abandoned. The export asks for every item to be retried and is then cancelled while it waits to try again, so
	/// every item of the buffer ends abandoned: none exported, none exhausted, none retried, and nothing is left pending.
	/// </summary>
	[Test]
	public async Task ACancelledWaitBeforeARetryAbandonsTheItemsThatWereWaiting()
	{
		await Gen.Int[1, 12].SampleAsync(async n =>
		{
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			using var cancel = new CancellationTokenSource();
			var time = new FakeTimeProvider();
			var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = Metered(name, 100, n, 1, 3, o =>
			{
				o.CancellationToken = cancel.Token;
				// the first wait is an hour on a clock nobody moves, so it only ends by cancellation. Dispose waits for the second.
				o.BufferOptions.ExportBackoffPeriod = i => i == 0 ? TimeSpan.FromHours(1) : TimeSpan.FromMilliseconds(1);
				o.ExportRetryableCountCallback = _ => waiting.TrySetResult(true);
				o.ExportBufferCallback = () => ended.TrySetResult(true);
			}, time);
			using var channel = new ScriptedChannel(options, (_, buffer, _) => Task.FromResult(new Response { RetryWhole = true }));

			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
			cancel.Cancel();
			await ended.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);

			Ended(metrics, "abandoned").Should().Be(n);
			Ended(metrics, "exported").Should().Be(0);
			Ended(metrics, "exhausted").Should().Be(0);
			metrics.Sum("elastic.channels.items.retried").Should().Be(0, "the wait before the retry never ended");
			PublishedMinusEndedIsPending(metrics);
			metrics.Observe("elastic.channels.items.pending").Should().Be(0);
		}, iter: 20);
	}

	/// <summary>
	/// A callback that throws cuts the export short: the items that were about to be sent again are abandoned. They were counted as retried first,
	/// because that is recorded when the next attempt is scheduled, before the callback runs.
	/// </summary>
	[Test]
	public async Task ACallbackThatThrowsAbandonsTheItemsItWasAboutToRetry()
	{
		await Gen.Int[1, 12].SampleAsync(async n =>
		{
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = Metered(name, 100, n, 1, 3, o =>
			{
				o.ExportRetryCallback = _ => throw new InvalidOperationException("scripted");
				o.ExportBufferCallback = () => ended.TrySetResult(true);
			});
			using var channel = new ScriptedChannel(options, (_, _, _) => Task.FromResult(new Response { RetryWhole = true }));

			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			await ended.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);

			Ended(metrics, "abandoned").Should().Be(n);
			Ended(metrics, "exported").Should().Be(0);
			Ended(metrics, "exhausted").Should().Be(0);
			metrics.Sum("elastic.channels.items.retried").Should().Be(n);
			PublishedMinusEndedIsPending(metrics);
		}, iter: 20);
	}

	/// <summary>Every measurement carries the channel's tag and the tags that were configured, and a channel that did not ask for metrics publishes none.</summary>
	[Test]
	public async Task EveryMeasurementCarriesTheConfiguredTagsAndAnUnmeteredChannelPublishesNone()
	{
		var name = Name();
		using var metrics = new MetricsRecorder(name);
		using (var channel = new ScriptedChannel(Metered(name, 100, 5, 1, 0, o => o.MetricsTags.Add(new("deployment", "blue")))))
		{
			for (var i = 0; i < 12; i++)
				channel.TryWrite(new Item(i)).Should().BeTrue();
			(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
			_ = metrics.Observe("elastic.channels.items.pending");
		}
		metrics.All.Should().NotBeEmpty();
		metrics.All.Should().OnlyContain(m => m.Tags.ContainsKey("channel") && Equals(m.Tags["deployment"], "blue"));

		var unmeteredName = Name();
		using var silent = new MetricsRecorder(unmeteredName);
		using (var channel = new ScriptedChannel(ScriptedChannel.Opts(100, 5, 1, 0, configure: o => o.MetricsName = unmeteredName)))
		{
			for (var i = 0; i < 12; i++)
				channel.TryWrite(new Item(i)).Should().BeTrue();
			(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
		}
		silent.All.Should().BeEmpty("EnableMetrics is off");
		double.IsNaN(silent.Observe("elastic.channels.items.pending")).Should().BeTrue();

		var defaultName = new MetricsRecorder(nameof(ScriptedChannel));
		using (defaultName)
		using (var channel = new ScriptedChannel(ScriptedChannel.Opts(100, 5, 1, 0, configure: o => o.EnableMetrics = true)))
		{
			channel.TryWrite(new Item(1)).Should().BeTrue();
			(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
			defaultName.Sum("elastic.channels.items.published").Should().BeGreaterThanOrEqualTo(1, "the channel tag defaults to the type name");
		}
	}

	/// <summary>
	/// A channel that is not given room counts the writes that had to wait. With room for everything nothing waits. When exports never finish and the inbound
	/// channel is at its limit, a write waits, on the clock of the channel, and is counted once.
	/// </summary>
	[Test]
	public async Task WritesThatHadToWaitForRoomAreCountedAndOthersAreNot()
	{
		await Gen.Int[0, 60].SampleAsync(async n =>
		{
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			using var channel = new ScriptedChannel(Metered(name, 1000, 10, 2, 0));
			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();
			metrics.Sum("elastic.channels.writes.blocked").Should().Be(0, "there was always room");
		}, iter: 20);

		var blockedName = Name();
		using var recorder = new MetricsRecorder(blockedName);
		var time = new FakeTimeProvider();
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var blocked = new ScriptedChannel(Metered(blockedName, 10, 2, 1, 0, time: time), async (_, _, _) =>
		{
			await release.Task.ConfigureAwait(false);
			return new Response();
		});
		// Write until a write does not finish: every write that has room finishes at once, and one that has to wait polls on a clock nobody moves.
		// A write that was only slow to be scheduled finishes soon after, with nothing counted, so it is waited for and the loop goes on.
		var written = 0;
		Task<bool> write;
		while (true)
		{
			write = blocked.WaitToWriteAsync(new Item(written++));
			await Task.Delay(20).ConfigureAwait(false);
			if (!write.IsCompleted)
			{
				var until = DateTime.UtcNow.AddSeconds(5);
				while (recorder.Sum("elastic.channels.writes.blocked") < 1 && !write.IsCompleted && DateTime.UtcNow < until)
					await Task.Delay(5).ConfigureAwait(false);
				if (!write.IsCompleted)
					break;
			}
			written.Should().BeLessThan(1000, "the inbound channel has a limit of 10 items");
		}
		recorder.Sum("elastic.channels.writes.blocked").Should().Be(1, "exactly one write had to wait, and every write before it had room");

		release.SetResult(true);
		// each poll of the wait creates the next timer on a continuation, so time is moved until the write is through, not a fixed number of times
		var deadline = DateTime.UtcNow.AddSeconds(20);
		while (!write.IsCompleted && DateTime.UtcNow < deadline)
		{
			time.Advance(TimeSpan.FromMilliseconds(100));
			await Task.Delay(5).ConfigureAwait(false);
		}
		write.IsCompleted.Should().BeTrue("the wait ends once the exports have made room and the clock has moved");
		_ = await write.ConfigureAwait(false);
		recorder.Sum("elastic.channels.writes.blocked").Should().Be(1, "the wait ending is not another blocked write");
	}
}
