// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Spool;
using TUnit.Core;

namespace Elastic.Channels.DiskSpooling.Tests;

public class ReaderCircuitTests
{
	private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
	private static ReaderCircuit New() => new(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));

	[Test]
	public void ItOpensAfterTheThresholdOfFailuresInARowAndASuccessResetsTheCount()
	{
		var c = New();
		c.Completed(false, true, T0);
		c.Completed(false, false, T0);
		c.Completed(false, true, T0);
		c.State.Should().Be(CircuitState.Closed);
		c.Completed(false, true, T0);
		c.State.Should().Be(CircuitState.Open);
		c.Next(T0).Should().Be(ReaderCircuit.Decision.Wait);
	}

	[Test]
	public void AfterTheBackoffOneProbeGoesThroughAndTheRestWait()
	{
		var c = New();
		c.Completed(false, true, T0);
		c.Completed(false, true, T0);
		c.Next(T0.AddSeconds(1)).Should().Be(ReaderCircuit.Decision.Probe);
		c.Leased(true);
		c.Next(T0.AddSeconds(1)).Should().Be(ReaderCircuit.Decision.Blocked);
		c.Completed(true, false, T0.AddSeconds(1));
		c.State.Should().Be(CircuitState.Closed);
		c.Next(T0.AddSeconds(1)).Should().Be(ReaderCircuit.Decision.Lease);
	}

	[Test]
	public void AFailedProbeOpensItAgainForLongerUpToTheMaximum()
	{
		var c = New();
		c.Completed(false, true, T0);
		c.Completed(false, true, T0);
		var now = T0;
		var waits = new System.Collections.Generic.List<double>();
		for (var i = 0; i < 5; i++)
		{
			waits.Add((c.OpenUntil - now).TotalSeconds);
			now = c.OpenUntil;
			c.Next(now).Should().Be(ReaderCircuit.Decision.Probe);
			c.Leased(true);
			c.Released(true, true, now);
		}
		waits.Should().Equal(1, 2, 4, 8, 8);
	}

	[Test]
	public void AProbeThatWasOnlyCancelledIsTriedAgain()
	{
		var c = New();
		c.Completed(false, true, T0);
		c.Completed(false, true, T0);
		c.Next(T0.AddSeconds(1));
		c.Leased(true);
		c.Released(true, false, T0.AddSeconds(1));
		c.State.Should().Be(CircuitState.HalfOpen);
		c.Next(T0.AddSeconds(1)).Should().Be(ReaderCircuit.Decision.Probe);
	}

	private enum Event { Lease, Done, Fail, Tick }

	[Test]
	public async Task NothingIsLeasedWhileOpenAndAtMostOneProbeIsOutAtATime()
	{
		await Gen.Enum<Event>().List[1, 60].SampleAsync(events =>
		{
			var c = New();
			var now = T0;
			var out_ = 0;
			var probeOut = false;
			foreach (var e in events)
			{
				switch (e)
				{
					case Event.Tick:
						now = now.AddMilliseconds(700);
						break;
					case Event.Lease:
					{
						var before = c.State;
						var d = c.Next(now);
						if (before == CircuitState.Open && now < c.OpenUntil)
							d.Should().Be(ReaderCircuit.Decision.Wait, "NO-LEASE-WHILE-OPEN");
						if (d == ReaderCircuit.Decision.Probe)
						{
							probeOut.Should().BeFalse("ONE-PROBE");
							probeOut = true;
							c.Leased(true);
						}
						else if (d == ReaderCircuit.Decision.Lease)
						{
							c.State.Should().Be(CircuitState.Closed);
							out_++;
							c.Leased(false);
						}
						break;
					}
					case Event.Done:
					case Event.Fail:
						if (probeOut)
						{
							probeOut = false;
							c.Completed(true, e == Event.Fail, now);
						}
						else if (out_ > 0)
						{
							out_--;
							c.Completed(false, e == Event.Fail, now);
						}
						break;
				}
			}
			return Task.CompletedTask;
		}, iter: 500);
	}

	[Test]
	public async Task TheSpoolLeavesTheBacklogOnDiskWhileTheCircuitIsOpenAndProbesWithOneAttempt()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		for (var i = 0; i < 4; i++)
			await spool.AppendAsync(SpoolHarness.Batch($"r{i}"), CancellationToken.None);
		for (var i = 0; i < 2; i++)
		{
			var lease = (await spool.LeaseAsync(CancellationToken.None))!;
			lease.IsProbe.Should().BeFalse();
			spool.Release(lease, true);
			// give the batch back: it is the same one that comes again
		}
		spool.Statistics.Circuit.Should().Be(CircuitState.Open);

		var waiting = spool.LeaseAsync(CancellationToken.None).AsTask();
		await Task.Delay(50);
		waiting.IsCompleted.Should().BeFalse("the circuit is open");
		h.Time.Advance(TimeSpan.FromSeconds(1));
		var probe = (await waiting.WaitAsync(TimeSpan.FromSeconds(5)))!;
		probe.IsProbe.Should().BeTrue();
		probe.MaxAttempts.Should().Be(1);
		spool.Release(probe, true);
		spool.Statistics.Circuit.Should().Be(CircuitState.Open, "a failed probe opens it again, and the batch is still on disk");
		spool.Statistics.PendingRecords.Should().Be(4);
		spool.Statistics.RejectedRecords.Should().Be(0);
		spool.Statistics.ExhaustedRecords.Should().Be(0);
	}
}
