// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Channels.DiskSpooling;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>The host end to end, in memory and on a clock the test owns: processors that drop and split, an output that is down and spools while another keeps up, a restart, idle cost.</summary>
public class PipelineHostTests
{
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

	internal sealed class TempDir : IDisposable
	{
		public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "host-" + Guid.NewGuid().ToString("N"));

		public void Dispose()
		{
			try
			{
				Directory.Delete(Path, true);
			}
			catch (IOException)
			{
				// not a failure of the host
			}
		}
	}

	internal static PipelineHostOptions HostOptions(string dir)
	{
		var options = new PipelineHostOptions
		{
			ExportSlots = 16,
			ProcessSlots = 8,
			SegmentBytes = 1024,
			DiskMaxBytes = 4L * 1024 * 1024,
			SpoolDirectory = dir
		};
		foreach (var cls in options.Classes.Values)
			cls.SpoolMaxBytes = 256 * 1024;
		return options;
	}

	internal static void KeepAll(ReadOnlySpan<Item> input, List<Item> output)
	{
		foreach (var item in input)
			output.Add(item);
	}

	/// <summary>
	/// Waits for work on other threads. What the code does with time is decided by the <paramref name="time"/> and nothing else: each poll moves the clock on,
	/// so a flush by age or a retry backoff happens, and the wait gives up after <see cref="Wait"/> of that clock. The real delay only lets threads run.
	/// </summary>
	internal static async Task Eventually(Func<bool> condition, string because, FakeTimeProvider time)
	{
		var step = TimeSpan.FromMilliseconds(10);
		for (var waited = TimeSpan.Zero; !condition(); waited += step)
		{
			if (waited > Wait)
				throw new TimeoutException("never became true: " + because);
			time.Advance(step);
			await Task.Delay(1).ConfigureAwait(false);
		}
	}

	/// <summary>Waits for work on other threads without moving any clock, for a test that measures the clock: only the code under test may move it.</summary>
	internal static async Task Settled(Func<bool> condition, string because)
	{
		for (var polls = 0; !condition(); polls++)
		{
			if (polls > (int)Wait.TotalMilliseconds)
				throw new TimeoutException("never became true: " + because);
			await Task.Delay(1).ConfigureAwait(false);
		}
	}

	/// <summary>An output that writes to a scripted channel; the channel is handed back for the test to look at.</summary>
	internal static Func<OutputContext, IPipelineOutput<Item>> Direct(Action<ScriptedChannel> got, Func<int, ArraySegment<Item>, CancellationToken, Task<Response>>? export = null) =>
		ctx =>
		{
			var options = ScriptedChannel.Opts(outbound: 10, concurrency: 1);
			ctx.Apply(options.BufferOptions);
			options.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1);
			var channel = new ScriptedChannel(options, export);
			got(channel);
			return new DirectOutput<Item>(channel, c => channel.WaitForDrainAsync(Wait, c), channel);
		};

	/// <summary>
	/// An output whose channel has a spool in front of it, of the size its class allows. What the destination answers is the test's to say. A destination that
	/// is down is retried for as long as the test runs (<paramref name="maxRetries"/>): a batch that runs out of attempts ends in the dead letter queue.
	/// </summary>
	internal static Func<OutputContext, IPipelineOutput<Item>> Spooled(Action<SpoolChannel, DiskSpool> got, Func<int[], CancellationToken, Task<SpoolResponse>>? answer = null, int maxRetries = 100000) =>
		ctx =>
		{
			var spool = ctx.OpenSpool();
			var options = SpoolChannel.Opts(spool, outbound: 10, concurrency: 1, maxRetries: maxRetries);
			ctx.Apply(options.BufferOptions);
			var channel = new SpoolChannel(options, answer);
			got(channel, spool);
			return new DirectOutput<Item>(channel, c => channel.WaitForDrainAsync(Wait, c), channel);
		};

	[Test]
	public async Task AProcessorThatDropsAndSplitsRunsOnTheExportOfTheInputChannel()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? output = null;
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", (input, result) =>
			{
				foreach (var item in input)
				{
					if (item.Id % 2 == 1)
						continue; // dropped
					result.Add(item);
					result.Add(new Item(item.Id + 1000)); // split
				}
			}, p => p.AddOutput("out", Direct(c => output = c)))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		for (var i = 0; i < 20; i++)
			pipeline.TryWrite(new Item(i)).Should().BeTrue();
		await host.StopAsync(default).ConfigureAwait(false);

		var expected = Enumerable.Range(0, 20).Where(i => i % 2 == 0).SelectMany(i => new[] { i, i + 1000 }).OrderBy(i => i);
		output!.SeenByCompletedExports().OrderBy(i => i).Should().Equal(expected);
		pipeline.ProcessedEvents.Should().Be(20);
		pipeline.ProducedEvents.Should().Be(20, "ten dropped, ten split in two");
	}

	[Test]
	public void TheGuardsReportEveryBrokenRuleAtOnceAndBeforeAnythingIsCreated()
	{
		var options = new PipelineHostOptions
		{
			ExportSlots = 2,
			ProcessSlots = 1,
			SegmentBytes = 1024,
			DiskMaxBytes = 5 * 1024,
			SpoolDirectory = "never-created"
		};
		var builder = new PipelineHostBuilder(options);
		foreach (var name in new[] { "a", "b", "c" })
			_ = builder.AddPipeline<Item, Item>(name, name == "c" ? "unknown" : "critical", KeepAll,
				p => p.AddOutput("out", _ => throw new InvalidOperationException("created before the checks"), concurrency: 99, spooled: true));

		var act = () => builder.Build();
		var message = act.Should().Throw<InvalidOperationException>().Which.Message;

		message.Should().Contain("export guarantees", "three critical outputs guarantee 4 each, over the 2 slots");
		message.Should().Contain("processing guarantees");
		message.Should().Contain("more than the 8 its class 'critical' allows", "99 is over the cap of the class");
		message.Should().Contain("'unknown'", "a class that is not configured");
		message.Should().Contain("The guarantees of the spools add up to 6 segments, more than the 5 segments", "two critical spools guarantee 3 segments each");
		Directory.Exists("never-created").Should().BeFalse();
	}

	[Test]
	public void ASpoolSmallerThanThreeSegmentsIsRefused()
	{
		var options = HostOptions("never-created");
		options.Classes["normal"].SpoolMaxBytes = 2048;
		var builder = new PipelineHostBuilder(options);
		_ = builder.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p.AddOutput("out", Direct(_ => { }), spooled: true));

		var act = () => builder.Build();
		act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("at least three segments of 1024");
	}

	[Test]
	public void ASoundConfigurationPassesTheGuards()
	{
		var options = HostOptions("x");
		PipelineHostGuards.Check(options,
		[
			new ChannelPlan("a (input)", "normal", ChannelRole.Process, 1),
			new ChannelPlan("a/out", "normal", ChannelRole.Export, 2),
			new ChannelPlan("a/out", "normal", ChannelRole.Spool, 2)
		]).Should().BeEmpty();
	}

	[Test]
	public async Task AnOutputThatIsDownKeepsItsBacklogOnDiskWhileTheOtherKeepsUpAndGetsItWhenItRecovers()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? healthy = null;
		DiskSpool? spool = null;
		var down = true;
		var delivered = new ConcurrentBag<int>();
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p
				.AddOutput("healthy", Direct(c => healthy = c))
				.AddOutput("archive", Spooled((_, s) => spool = s, (ids, _) =>
				{
					if (Volatile.Read(ref down))
						return Task.FromResult(new SpoolResponse { Failed = true });
					foreach (var id in ids)
						delivered.Add(id);
					return Task.FromResult(new SpoolResponse());
				}), spooled: true))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		for (var i = 0; i < 100; i++)
			pipeline.TryWrite(new Item(i)).Should().BeTrue();

		// the pipeline is not held up by the output that is down: its batches are on disk, and the other output got everything
		await Eventually(() => healthy!.SeenByCompletedExports().Length == 100, "the healthy output got every event", time).ConfigureAwait(false);
		await Eventually(() => spool!.Statistics.AppendedRecords == 100, "the down output has every event on disk", time).ConfigureAwait(false);
		delivered.Should().BeEmpty();
		spool!.Statistics.PendingRecords.Should().BeGreaterThan(0, "none of it ended: the destination is down");

		Volatile.Write(ref down, false);
		await Eventually(() => delivered.Distinct().Count() == 100 && spool.Statistics.PendingRecords == 0, "the spool drained into the recovered destination", time).ConfigureAwait(false);
		await host.StopAsync(default).ConfigureAwait(false);
	}

	[Test]
	public void TheDiskBudgetIsTheDiskInSegmentsAndEveryGuaranteeOfASpoolMustFitIt()
	{
		using var dir = new TempDir();
		var options = HostOptions(dir.Path);
		options.DiskMaxBytes = 100 * options.SegmentBytes;
		using var host = new PipelineHostBuilder(options, new FakeTimeProvider())
			.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p.AddOutput("out", Direct(_ => { })))
			.Build();
		host.DiskBudget!.Total.Should().Be(100);
	}

	[Test]
	public void ASpoolGuaranteeUnderThreeSegmentsAndAWeightUnderOneAreRefused()
	{
		var options = HostOptions("never-created");
		options.Classes["normal"].SpoolGuaranteeSegments = 2;
		options.Classes["normal"].SpoolWeight = 0;
		var builder = new PipelineHostBuilder(options);
		_ = builder.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p.AddOutput("out", Direct(_ => { }), spooled: true));

		var act = () => builder.Build();
		var message = act.Should().Throw<InvalidOperationException>().Which.Message;
		message.Should().Contain("guarantees 2 segments").And.Contain("SpoolWeight must be at least 1");
	}

	[Test]
	public void ASpoolIsOpenedWithWhatItsClassSaysOnTheDiskBudgetOfTheHost()
	{
		using var dir = new TempDir();
		var options = HostOptions(dir.Path);
		var gold = options.Classes["critical"];
		gold.SpoolGuaranteeSegments = 5;
		gold.SpoolWeight = 7;
		gold.SpoolMaxBytes = 64 * options.SegmentBytes;
		gold.SpoolFullMode = SpoolFullMode.DropOldest;
		OutputContext? context = null;
		using var host = new PipelineHostBuilder(options, new FakeTimeProvider())
			.AddPipeline<Item, Item>("p", "critical", KeepAll, p => p.AddOutput("out", ctx =>
			{
				context = ctx;
				return Direct(_ => { })(ctx);
			}))
			.Build();

		var spool = context!.SpoolOptions();
		spool.Budget.Should().BeSameAs(host.DiskBudget);
		spool.BudgetGuarantee.Should().Be(5);
		spool.BudgetWeight.Should().Be(7);
		spool.MaxBytes.Should().Be(64 * options.SegmentBytes);
		spool.SegmentMaxBytes.Should().Be(options.SegmentBytes);
		spool.FullMode.Should().Be(SpoolFullMode.DropOldest);
		spool.Directory.Should().Be(Path.Combine(dir.Path, "p", "out"));
	}

	[Test]
	public async Task ABulkSpoolThatFillsTheSharedDiskCannotTakeTheSegmentsGuaranteedToACriticalSpool()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		var options = HostOptions(dir.Path);
		options.DiskMaxBytes = 12 * options.SegmentBytes; // 12 segments: critical is guaranteed 3, so bulk can never hold more than 9
		options.Classes["critical"].SpoolMaxBytes = 100 * options.SegmentBytes;
		options.Classes["bulk"].SpoolMaxBytes = 100 * options.SegmentBytes;
		options.Classes["bulk"].SpoolFullMode = SpoolFullMode.DropNewest;
		DiskSpool? bulkSpool = null, criticalSpool = null;
		var down = new Func<int[], CancellationToken, Task<SpoolResponse>>((_, _) => Task.FromResult(new SpoolResponse { Failed = true }));
		using var host = new PipelineHostBuilder(options, time)
			.AddPipeline<Item, Item>("bulk", "bulk", KeepAll, p => p.AddOutput("out", Spooled((_, s) => bulkSpool = s, down), spooled: true))
			.AddPipeline<Item, Item>("critical", "critical", KeepAll, p => p.AddOutput("out", Spooled((_, s) => criticalSpool = s, down), spooled: true))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		for (var i = 0; i < 3000; i++)
			_ = host.Get<Item, Item>("bulk").TryWrite(new Item(i));
		await Settled(() => bulkSpool!.Statistics.BudgetUnits >= 9, "bulk took all the segments it could").ConfigureAwait(false);
		await Task.Delay(200).ConfigureAwait(false); // more would show here: nothing moves a fake clock, so this is real time for the spool's own work
		bulkSpool!.Statistics.BudgetUnits.Should().Be(9, "12 segments, 3 of them guaranteed to the critical spool");

		for (var i = 0; i < 20; i++)
			host.Get<Item, Item>("critical").TryWrite(new Item(i)).Should().BeTrue();
		await Eventually(() => criticalSpool!.Statistics.AppendedRecords == 20, "critical still has room on disk", time).ConfigureAwait(false);
		criticalSpool!.Statistics.BudgetUnits.Should().BeGreaterThan(0);
		host.DiskBudget!.Total.Should().Be(12);
		(bulkSpool.Statistics.BudgetUnits + criticalSpool.Statistics.BudgetUnits).Should().BeLessThanOrEqualTo(12);

		// both destinations are down, so the drain gives up when its timeout has passed on the clock of the host: the clock has to move
		var stop = host.StopAsync(default);
		for (var polls = 0; !stop.IsCompleted && polls < 10000; polls++)
		{
			time.Advance(TimeSpan.FromSeconds(1));
			await Task.Delay(1).ConfigureAwait(false);
		}
		await stop.WaitAsync(Wait).ConfigureAwait(false);
	}

	[Test]
	public async Task WhatDidNotEndBeforeTheHostWentAwayIsSentAgainByTheNextRun()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		DiskSpool? firstSpool = null;
		var first = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p
				.AddOutput("down", Spooled((_, s) => firstSpool = s, (_, _) => Task.FromResult(new SpoolResponse { Failed = true })), spooled: true))
			.Build();
		await first.StartAsync(default).ConfigureAwait(false);
		var pipeline = first.Get<Item, Item>("p");
		for (var i = 0; i < 30; i++)
			pipeline.TryWrite(new Item(i)).Should().BeTrue();
		await Eventually(() => firstSpool!.Statistics.AppendedRecords == 30, "on disk", time).ConfigureAwait(false);
		first.Dispose(); // the process goes away with the destination down

		var delivered = new ConcurrentBag<int>();
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p.AddOutput("down", Spooled((_, _) => { }, (ids, _) =>
			{
				foreach (var id in ids)
					delivered.Add(id);
				return Task.FromResult(new SpoolResponse());
			}), spooled: true))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		// nothing is written in the second run: the channel of the output finds the backlog in its spool and sends it
		await Eventually(() => Enumerable.Range(0, 30).All(delivered.Contains), "the next run sent everything again", time).ConfigureAwait(false);
	}

	[Test]
	public async Task IdlePipelinesCreateNoTimersAndStartNothing()
	{
		using var dir = new TempDir();
		var time = new RecordingTimeProvider();
		var hostOptions = HostOptions(dir.Path);
		hostOptions.ExportSlots = 100;
		hostOptions.ProcessSlots = 100;
		var builder = new PipelineHostBuilder(hostOptions, time);
		var channels = new ConcurrentBag<ScriptedChannel>();
		for (var n = 0; n < 10; n++)
			_ = builder.AddPipeline<Item, Item>($"p{n}", "normal", KeepAll, p => p.AddOutput("direct", Direct(channels.Add)), processConcurrency: 1);
		using var host = builder.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		// the loops of a channel start on its first write, synchronously: a minute of the clock is all there is to see
		time.Advance(TimeSpan.FromMinutes(1));

		time.TimersCreated.Should().Be(0, "no channel starts its loops, or arms its flush timer, before its first write");
		time.Arms.Should().Be(0);
		host.Pipelines.Cast<Pipeline<Item, Item>>().Should().OnlyContain(p => p.InputChannel == null, "the channel of single events is created by the first single event");
		channels.Should().OnlyContain(c => !c.OutboundStarted, "an output channel that was never written to has no loops");
		await host.StopAsync(default).ConfigureAwait(false);
	}

	[Test]
	public async Task ABatchIsProcessedWhereItIsWrittenWithoutAChannel()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? output = null;
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", Processors.Map<Item, Item>(i => new Item(i.Id + 100)), p => p.AddOutput("out", Direct(c => output = c)))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		await pipeline.WriteBatchAsync(Enumerable.Range(0, 10).Select(i => new Item(i)).ToArray()).ConfigureAwait(false);

		pipeline.ProcessedBatches.Should().Be(1, "one batch in, one batch through the processor, on the thread of the caller");
		pipeline.ProcessedEvents.Should().Be(10);
		pipeline.InputChannel.Should().BeNull("a pipeline that is only written to in batches has no channel");
		await host.StopAsync(default).ConfigureAwait(false);
		output!.SeenByCompletedExports().OrderBy(i => i).Should().Equal(Enumerable.Range(100, 10));
	}

	[Test]
	public async Task SingleEventsAndBatchesShareTheCountersOfThePipeline()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? output = null;
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", KeepAll, p => p.AddOutput("out", Direct(c => output = c)))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		await pipeline.WriteBatchAsync(new[] { new Item(0), new Item(1), new Item(2) }).ConfigureAwait(false);
		pipeline.TryWrite(new Item(3)).Should().BeTrue();
		pipeline.InputChannel.Should().NotBeNull("the first single event creates it");
		await host.StopAsync(default).ConfigureAwait(false);

		pipeline.ProcessedEvents.Should().Be(4);
		output!.SeenByCompletedExports().OrderBy(i => i).Should().Equal(0, 1, 2, 3);
	}

	[Test]
	public async Task TheConcurrencyOfAPipelineIsOneLimitForBatchesAndSingleEvents()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		using var inside = new ManualResetEventSlim(false);
		using var release = new ManualResetEventSlim(false);
		var running = 0;
		var peak = 0;
		using var host = new PipelineHostBuilder(HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", (input, output) =>
			{
				var now = Interlocked.Increment(ref running);
				peak = Math.Max(peak, now);
				inside.Set();
				release.Wait();
				_ = Interlocked.Decrement(ref running);
				KeepAll(input, output);
			}, p => p.AddOutput("out", Direct(_ => { })).ConfigureInput(i => i.BufferOptions.OutboundBufferMaxSize = 1), processConcurrency: 1)
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		var first = Task.Run(async () => await pipeline.WriteBatchAsync(new[] { new Item(0) }).ConfigureAwait(false));
		inside.Wait(Wait).Should().BeTrue();
		var second = Task.Run(async () => await pipeline.WriteBatchAsync(new[] { new Item(1) }).ConfigureAwait(false));
		pipeline.TryWrite(new Item(2)).Should().BeTrue();
		await Settled(() => pipeline.InputChannel != null, "the single event reached the channel").ConfigureAwait(false);
		await Task.Delay(50).ConfigureAwait(false); // an absence: nothing else gets in while the one place is taken
		peak.Should().Be(1, "a batch, another batch and a single event are three writers for one place");

		release.Set();
		await Task.WhenAll(first, second).ConfigureAwait(false);
		await Eventually(() => pipeline.ProcessedEvents == 3, "all three were processed, one at a time", time).ConfigureAwait(false);
		peak.Should().Be(1);
	}

	[Test]
	public async Task PipelinesOfAHostShareTheProcessingSlotsOfTheirClasses()
	{
		using var dir = new TempDir();
		var time = new FakeTimeProvider();
		var options = HostOptions(dir.Path);
		options.ProcessSlots = 1;
		foreach (var cls in options.Classes.Values)
			cls.ProcessGuaranteePerChannel = 0;
		using var inside = new ManualResetEventSlim(false);
		using var release = new ManualResetEventSlim(false);
		using var host = new PipelineHostBuilder(options, time)
			.AddPipeline<Item, Item>("a", "normal", (input, output) =>
			{
				inside.Set();
				release.Wait();
				KeepAll(input, output);
			}, p => p.AddOutput("out", Direct(_ => { })))
			.AddPipeline<Item, Item>("b", "normal", KeepAll, p => p.AddOutput("out", Direct(_ => { })))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		var first = Task.Run(async () => await host.Get<Item, Item>("a").WriteBatchAsync(new[] { new Item(0) }).ConfigureAwait(false));
		inside.Wait(Wait).Should().BeTrue();
		var second = host.Get<Item, Item>("b").WriteBatchAsync(new[] { new Item(1) }).AsTask();
		second.IsCompleted.Should().BeFalse("the one processing slot of the host is held by the other pipeline");
		host.ProcessLimiter.Held.Should().Be(1);

		release.Set();
		await Task.WhenAll(first, second).WaitAsync(Wait).ConfigureAwait(false);
		host.ProcessLimiter.Held.Should().Be(0);
	}
}
