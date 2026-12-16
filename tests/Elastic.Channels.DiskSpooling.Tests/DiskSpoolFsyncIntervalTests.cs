// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>With <see cref="SpoolDurability.FsyncInterval"/> a write is synced within the interval, also when nothing is written after it.</summary>
public class DiskSpoolFsyncIntervalTests
{
	private sealed class CountingTime : FakeTimeProvider
	{
		public int Created { get; private set; }

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			Created++;
			return base.CreateTimer(callback, state, dueTime, period);
		}
	}

	private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

	private static Task<DiskSpool> StartAsync(SpoolHarness h) =>
		h.StartAsync(o =>
		{
			o.Durability = SpoolDurability.FsyncInterval;
			o.FsyncInterval = Interval;
		});

	[Test]
	public async Task ABatchThatNothingFollowsIsSyncedWhenTheIntervalHasPassed()
	{
		var h = new SpoolHarness();
		var spool = await StartAsync(h);
		h.Time.Advance(Interval);
		await spool.AppendAsync(SpoolHarness.Batch("first, synced at once"), CancellationToken.None);
		h.Time.Advance(TimeSpan.FromMilliseconds(100));
		await spool.AppendAsync(SpoolHarness.Batch("second, inside the interval"), CancellationToken.None);

		h.Time.Advance(Interval);

		h.Faulty.CrashMachine();

		using var restarted = await StartAsync(h);
		(await SpoolHarness.DrainAsync(restarted)).Should().Equal("first, synced at once", "second, inside the interval");
	}

	[Test]
	public async Task AnIdleSpoolHasNoTimerArmed()
	{
		var time = new CountingTime { };
		time.SetUtcNow(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
		var h = new SpoolHarness(null, time);
		using var spool = await StartAsync(h);
		time.Created.Should().Be(0);
		time.Advance(Interval);

		await spool.AppendAsync(SpoolHarness.Batch("synced at once"), CancellationToken.None);
		time.Created.Should().Be(0, "the write was synced, nothing waits");

		h.Time.Advance(TimeSpan.FromMilliseconds(100));
		await spool.AppendAsync(SpoolHarness.Batch("inside the interval"), CancellationToken.None);
		time.Created.Should().Be(1);

		h.Time.Advance(Interval);
		h.Time.Advance(Interval * 5);
		time.Created.Should().Be(1, "the timer fired, and nothing is left to sync: no other is armed");
	}

	[Test]
	public async Task AWriteInsideTheIntervalIsLostByACrashOfTheMachineBeforeItFires()
	{
		var h = new SpoolHarness();
		var spool = await StartAsync(h);
		h.Time.Advance(Interval);
		await spool.AppendAsync(SpoolHarness.Batch("first"), CancellationToken.None);
		h.Time.Advance(TimeSpan.FromMilliseconds(100));
		await spool.AppendAsync(SpoolHarness.Batch("second"), CancellationToken.None);
		h.Faulty.CrashMachine();

		using var restarted = await StartAsync(h);
		(await SpoolHarness.DrainAsync(restarted)).Should().Equal("first");
	}
}
