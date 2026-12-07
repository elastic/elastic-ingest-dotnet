// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Diagnostics;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The gate both fronts of a channel go through, <c>docs/architecture/exporter.md</c> invariant 2.</summary>
public class ExportGateUnitProperties
{
	/// <summary>However many enter and whatever the target, no more than the target run, and when there are enough, that many do.</summary>
	[Test]
	public async Task NoMoreThanTheTargetRunAndThatManyDoWhenThereAreEnough()
	{
		await Gen.Select(Gen.Int[1, 6], Gen.Int[1, 30]).SampleAsync(async x =>
		{
			var (target, entrants) = x;
			var together = Math.Min(target, entrants);
			var gate = new ExportGate(() => target);
			var running = 0;
			var highest = 0;
			var met = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			await Task.WhenAll(Enumerable.Range(0, entrants).Select(_ => Task.Run(async () =>
			{
				await gate.EnterAsync();
				var now = Interlocked.Increment(ref running);
				int seen;
				while ((seen = Volatile.Read(ref highest)) < now && Interlocked.CompareExchange(ref highest, now, seen) != seen) { }
				if (now >= together)
					met.TrySetResult(true);
				await met.Task.WaitAsync(TimeSpan.FromSeconds(10));
				await Task.Yield();
				Interlocked.Decrement(ref running);
				gate.Exit();
			})));
			highest.Should().Be(together);
			gate.Running.Should().Be(0);
		}, iter: 60);
	}

	/// <summary>A target that went down holds entrants back until enough exited; one that went up lets waiting entrants in once told.</summary>
	[Test]
	public async Task EntrantsFollowATargetThatMoves()
	{
		var target = 1;
		var gate = new ExportGate(() => Volatile.Read(ref target));
		await gate.EnterAsync();

		var second = gate.EnterAsync().AsTask();
		await Task.Delay(50);
		second.IsCompleted.Should().BeFalse("one runs and the target is one");

		Volatile.Write(ref target, 2);
		gate.TargetChanged();
		await second.WaitAsync(TimeSpan.FromSeconds(10));
		gate.Running.Should().Be(2);

		Volatile.Write(ref target, 1);
		var third = gate.EnterAsync().AsTask();
		gate.Exit();
		await Task.Delay(50);
		third.IsCompleted.Should().BeFalse("one still runs and the target is one");
		gate.Exit();
		await third.WaitAsync(TimeSpan.FromSeconds(10));
		gate.Running.Should().Be(1);
	}

	/// <summary>A cancelled wait does not count and does not take the place of the next one.</summary>
	[Test]
	public async Task ACancelledWaitLeavesNothingBehind()
	{
		var gate = new ExportGate(() => 1);
		await gate.EnterAsync();
		using var cts = new CancellationTokenSource();
		var cancelled = gate.EnterAsync(cts.Token).AsTask();
		var waiting = gate.EnterAsync().AsTask();
		cts.Cancel();
		var act = () => cancelled;
		await act.Should().ThrowAsync<OperationCanceledException>();
		gate.Running.Should().Be(1);
		gate.Exit();
		await waiting.WaitAsync(TimeSpan.FromSeconds(10));
		gate.Running.Should().Be(1);
	}

	/// <summary>Pushing and pulling at the same time never runs more exports than the channel allows.</summary>
	[Test]
	public async Task PushAndPullTogetherStayWithinTheTarget()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 5, ExportMaxConcurrency = 3, InboundBufferMaxSize = 1_000 }, observeConcurrency: true);
		var pulls = Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
			channel.IngestAllAsync(Enumerable.Range(0, 100).Select(i => new NoopBufferedChannel.NoopEvent { Id = i })))));
		for (var i = 0; i < 100; i++)
			while (!channel.TryWrite(new NoopBufferedChannel.NoopEvent { Id = i }))
				await Task.Delay(1);
		await pulls;
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		channel.ObservedConcurrency.Should().BeInRange(1, 3);
	}
}
