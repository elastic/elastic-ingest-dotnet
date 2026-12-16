// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>Inputs that pull: a loop the host starts after the outputs, restarts with a backoff on its clock when it throws, and stops before it drains.</summary>
public class PipelineInputTests
{
	private static PipelineHostBuilder Host(string dir, FakeTimeProvider time, out Func<ScriptedChannel?> output, Func<IPipelineWriter<Item>, CancellationToken, Task> run, InputRestartOptions? restart = null)
	{
		ScriptedChannel? channel = null;
		output = () => channel;
		return new PipelineHostBuilder(PipelineHostTests.HostOptions(dir), time)
			.AddPipeline<Item, Item>("p", "normal", PipelineHostTests.KeepAll, p => p
				.AddOutput("out", PipelineHostTests.Direct(c => channel = c))
				.AddInput("loop", run, restart));
	}

	/// <summary>Waits until the supervisor has armed its <paramref name="arms"/>th wait. Moving the clock before that would move it before the timer exists.</summary>
	private static Task Waiting(RecordingTimeProvider time, int arms) => PipelineHostTests.Settled(() => time.Arms >= arms, $"the supervisor is waiting to restart ({arms})");

	private static async Task<PipelineInput> Started(PipelineHost host)
	{
		await host.StartAsync(default).ConfigureAwait(false);
		return host.Get<Item, Item>("p").Inputs.Single();
	}

	private sealed class Starts(FakeTimeProvider time)
	{
		private readonly ConcurrentQueue<TimeSpan> _at = new();
		private readonly DateTimeOffset _origin = time.GetUtcNow();

		public void Record() => _at.Enqueue(time.GetUtcNow() - _origin);

		public TimeSpan[] At => _at.ToArray();
	}

	[Test]
	public async Task ALoopWritesBatchesAndTheHostStopsItBeforeAnythingIsDrained()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		var stopped = false;
		using var host = Host(dir.Path, time, out var output, async (writer, ct) =>
		{
			for (var page = 0; page < 3; page++)
				await writer.WriteBatchAsync(Enumerable.Range(page * 3, 3).Select(i => new Item(i)).ToArray(), ct).ConfigureAwait(false);
			try
			{
				await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
			}
			finally
			{
				stopped = true;
			}
		}).Build();
		var input = await Started(host).ConfigureAwait(false);
		await PipelineHostTests.Settled(() => host.Get<Item, Item>("p").ProcessedEvents == 9, "three pages were written").ConfigureAwait(false);
		input.IsRunning.Should().BeTrue();

		await host.StopAsync(default).ConfigureAwait(false);

		stopped.Should().BeTrue("its token was cancelled");
		input.IsRunning.Should().BeFalse();
		input.Restarts.Should().Be(0);
		output()!.SeenByCompletedExports().OrderBy(i => i).Should().Equal(Enumerable.Range(0, 9));
	}

	[Test]
	public async Task JitterTakesAPartOfTheWaitOffAndTheWaitsStillDoubleFromTheLengthWithoutIt()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		var draws = new Queue<double>([1.0, 0.0, 0.5]);
		using var host = Host(dir.Path, time, out _, (_, _) => throw new InvalidOperationException("the source is down"),
			new InputRestartOptions { Jitter = 0.5, JitterSource = () => draws.Dequeue() }).Build();
		var input = await Started(host).ConfigureAwait(false);

		await Waiting(time, 1).ConfigureAwait(false);
		time.Advance(TimeSpan.FromMilliseconds(500));
		await PipelineHostTests.Settled(() => input.Starts == 2, "restarted after 500 ms").ConfigureAwait(false);
		await Waiting(time, 2).ConfigureAwait(false);
		time.Advance(TimeSpan.FromSeconds(2));
		await PipelineHostTests.Settled(() => input.Starts == 3, "restarted after 2 s").ConfigureAwait(false);
		await Waiting(time, 3).ConfigureAwait(false);

		// a second less half of it, then two seconds in full, then four less a quarter of it: a wait that was jittered is not what the next one doubles
		time.DueTimes.Should().ContainInOrder(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
	}

	[Test]
	[Arguments(-0.1)]
	[Arguments(1.5)]
	[Arguments(double.NaN)]
	public void AJitterOutsideZeroToOneIsRefused(double jitter)
	{
		using var dir = new PipelineHostTests.TempDir();
		var builder = Host(dir.Path, new FakeTimeProvider(), out _, (_, _) => Task.CompletedTask, new InputRestartOptions { Jitter = jitter });
		var act = () => builder.Build();
		act.Should().Throw<ArgumentOutOfRangeException>();
	}

	[Test]
	public async Task AFailingLoopIsRestartedAfterWaitsThatDoubleOnTheClockOfTheHost()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		var starts = new Starts(time);
		using var host = Host(dir.Path, time, out _, (_, _) =>
		{
			starts.Record();
			throw new InvalidOperationException("the source is down");
		}).Build();
		var input = await Started(host).ConfigureAwait(false);

		await Waiting(time, 1).ConfigureAwait(false);
		time.Advance(TimeSpan.FromMilliseconds(999));
		input.Starts.Should().Be(1, "the first wait is a second");
		time.Advance(TimeSpan.FromMilliseconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 2, "restarted after 1 s").ConfigureAwait(false);
		await Waiting(time, 2).ConfigureAwait(false);
		time.Advance(TimeSpan.FromSeconds(1));
		input.Starts.Should().Be(2, "the second wait is two seconds: one is not enough");
		time.Advance(TimeSpan.FromSeconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 3, "restarted after 2 s").ConfigureAwait(false);
		await Waiting(time, 3).ConfigureAwait(false);
		time.Advance(TimeSpan.FromSeconds(3));
		input.Starts.Should().Be(3, "the third wait is four seconds: three are not enough");
		time.Advance(TimeSpan.FromSeconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 4, "restarted after 4 s").ConfigureAwait(false);

		starts.At.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7));		input.Failures.Should().Be(4);
		input.Restarts.Should().Be(3);
		input.LastError.Should().BeOfType<InvalidOperationException>();
		await host.StopAsync(default).ConfigureAwait(false);
		input.IsRunning.Should().BeFalse();
	}

	[Test]
	public async Task TheWaitStopsGrowingAtItsMaximum()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		var starts = new Starts(time);
		using var host = Host(dir.Path, time, out _, (_, _) =>
		{
			starts.Record();
			throw new InvalidOperationException("down");
		}, new InputRestartOptions { MaxBackoff = TimeSpan.FromSeconds(3) }).Build();
		var input = await Started(host).ConfigureAwait(false);

		foreach (var (wait, n) in new[] { (1, 2), (2, 3), (3, 4), (3, 5) })
		{
			await Waiting(time, n - 1).ConfigureAwait(false);
			time.Advance(TimeSpan.FromSeconds(wait));
			await PipelineHostTests.Settled(() => input.Starts == n, $"start {n}").ConfigureAwait(false);
		}

		starts.At.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(9));
	}

	[Test]
	public async Task ALoopThatRanHealthyBeforeItFailedStartsOverFromTheShortWait()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		var run = 0;
		using var host = Host(dir.Path, time, out _, (_, _) =>
		{
			if (Interlocked.Increment(ref run) == 2)
				time.Advance(TimeSpan.FromSeconds(40)); // longer than HealthyAfter
			throw new InvalidOperationException("down");
		}).Build();
		var input = await Started(host).ConfigureAwait(false);

		await Waiting(time, 1).ConfigureAwait(false);
		time.Advance(TimeSpan.FromSeconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 2 && input.Failures == 2, "the second run was healthy for 40 s, then failed").ConfigureAwait(false);
		await Waiting(time, 2).ConfigureAwait(false);

		// without the reset the wait would be 2 s
		time.Advance(TimeSpan.FromSeconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 3, "a second after a healthy run").ConfigureAwait(false);
	}

	[Test]
	public async Task ALoopThatReturnsIsFinishedAndIsNotRestarted()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		using var host = Host(dir.Path, time, out _, (writer, ct) => writer.WriteBatchAsync(new[] { new Item(1) }, ct).AsTask()).Build();
		var input = await Started(host).ConfigureAwait(false);

		await PipelineHostTests.Settled(() => input.IsCompleted, "the loop returned").ConfigureAwait(false);
		time.Advance(TimeSpan.FromHours(1));

		input.Starts.Should().Be(1);
		input.IsRunning.Should().BeFalse();
		await host.StopAsync(default).ConfigureAwait(false);
	}

	[Test]
	public async Task EveryFailureIsReportedAndACallbackThatThrowsDoesNotEndTheSupervision()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		var seen = new ConcurrentQueue<string>();
		using var host = Host(dir.Path, time, out _, (_, _) => throw new InvalidOperationException("boom"), new InputRestartOptions
		{
			OnFailure = e =>
			{
				seen.Enqueue(e.Message);
				throw new InvalidOperationException("the callback is broken too");
			}
		}).Build();
		var input = await Started(host).ConfigureAwait(false);

		await Waiting(time, 1).ConfigureAwait(false);
		time.Advance(TimeSpan.FromSeconds(1));
		await PipelineHostTests.Settled(() => input.Starts == 2, "restarted although the callback threw").ConfigureAwait(false);

		seen.Should().Equal("boom", "boom");
	}

	[Test]
	public async Task OutputsStartBeforeInputsAndInputsStopBeforeOutputsAreDrained()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		var log = new ConcurrentQueue<string>();
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", PipelineHostTests.KeepAll, p => p
				.AddOutput("out", _ => new LoggingOutput(log))
				.AddInput("loop", async (_, ct) =>
				{
					log.Enqueue("input started");
					try
					{
						await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
					}
					finally
					{
						log.Enqueue("input stopped");
					}
				}))
			.Build();

		await host.StartAsync(default).ConfigureAwait(false);
		await PipelineHostTests.Settled(() => log.Contains("input started"), "the input started").ConfigureAwait(false);
		await host.StopAsync(default).ConfigureAwait(false);

		log.ToArray().Should().Equal("output started", "input started", "input stopped", "output drained");
	}

	[Test]
	public async Task AStopThatIsCutShortDoesNotWaitForALoopThatIgnoresItsToken()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var host = Host(dir.Path, time, out _, async (_, _) => await never.Task.ConfigureAwait(false)).Build();
		await Started(host).ConfigureAwait(false);
		using var cut = new CancellationTokenSource();

		var stop = host.Get<Item, Item>("p").StopInputsAsync(cut.Token);
		stop.IsCompleted.Should().BeFalse("the loop does not return");
		cut.Cancel();
		await stop.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

		never.SetResult();
	}

	[Test]
	public async Task AFailingInputDoesNotHoldBackAnotherPipeline()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? healthy = null;
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("broken", "normal", PipelineHostTests.KeepAll, p => p
				.AddOutput("out", PipelineHostTests.Direct(_ => { }))
				.AddInput("loop", (_, _) => throw new InvalidOperationException("down")))
			.AddPipeline<Item, Item>("fine", "normal", PipelineHostTests.KeepAll, p => p
				.AddOutput("out", PipelineHostTests.Direct(c => healthy = c))
				.AddInput("loop", async (writer, ct) =>
				{
					await writer.WriteBatchAsync(new[] { new Item(7) }, ct).ConfigureAwait(false);
					await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
				}))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		await PipelineHostTests.Settled(
			() => host.Get<Item, Item>("fine").ProcessedEvents == 1 && host.Get<Item, Item>("broken").Inputs.Single().Failures > 0,
			"the other pipeline went on and the broken input failed").ConfigureAwait(false);
		await host.StopAsync(default).ConfigureAwait(false);

		healthy!.SeenByCompletedExports().Should().Equal(7);
		host.Get<Item, Item>("broken").Inputs.Single().Failures.Should().BeGreaterThan(0);
	}

	private sealed class LoggingOutput(ConcurrentQueue<string> log) : IPipelineOutput<Item>
	{
		public ValueTask WriteBatchAsync(IReadOnlyList<Item> batch, CancellationToken ctx) => default;

		public void Start()
		{
			// If an input could start before this returns, it would show here. In the right order nothing happens in these 200 ms of real time, because no input
			// has been started yet: the wait is how an absence is seen, and it is the only place in these tests that waits on the real clock.
			_ = SpinWait.SpinUntil(() => log.Contains("input started"), TimeSpan.FromMilliseconds(200));
			log.Enqueue("output started");
		}

		public Task DrainAsync(CancellationToken ctx)
		{
			log.Enqueue("output drained");
			return Task.CompletedTask;
		}

		public void Dispose()
		{ }
	}
}
