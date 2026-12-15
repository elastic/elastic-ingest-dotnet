// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Tests;
using TUnit.Core;

namespace Elastic.Channels.Tests.Spool;

/// <summary>
/// What the spool reader does when Elasticsearch does not answer, as a specification. A request that failed as a whole, no response or a
/// 429 or 5xx for the request, is not the fault of the records in it: after two such failures in a row the reader stops leasing batches
/// and the backlog stays on disk. Batches already in flight finish their retries, and only they can end up in the dead letter queue.
/// After a backoff one probe batch is leased with a single attempt; when it fails its frame is released and stays on disk, and the backoff
/// grows. Counts are bounded at two, which is as many as the requirements need to tell one from many.
/// </summary>
public class ReaderCircuitSpecTests
{
	private enum Ph : byte { Closed, Open, HalfOpen }

	private enum Last : byte { None, Leased, Refused, DeadLettered }

	/// <summary><paramref name="InFlight"/> counts the batches leased as usual, <paramref name="Probes"/> the probe batch.</summary>
	private readonly record struct S(Ph Ph, byte Fails, byte InFlight, byte Probes, byte Level, Last Last)
	{
		public S To(Ph ph) => this with { Ph = ph, Last = Last.None };
	}

	private const int Threshold = 2;

	private static Spec<S> Model() =>
		Spec.From(new S(Ph.Closed, 0, 0, 0, 0, Last.None))
			.Action("Lease", s => s.Ph switch
			{
				Ph.Closed when s.InFlight < 2 => s with { InFlight = (byte)(s.InFlight + 1), Last = Last.Leased },
				// nothing is leased while the circuit is open: the backlog stays on disk
				Ph.Open => s with { Last = Last.Refused },
				_ => s with { Last = Last.None }
			})
			.Action("LeaseProbe", s => s is { Ph: Ph.HalfOpen, Probes: 0 } ? s with { Probes = 1, Last = Last.Leased } : s with { Last = Last.None })
			// a batch in flight got an answer for the request
			.Action("Succeed", s => s.InFlight > 0 ? s with { InFlight = (byte)(s.InFlight - 1), Fails = s.Ph == Ph.Closed ? (byte)0 : s.Fails, Last = Last.None } : s with { Last = Last.None })
			// a request failed as a whole: the batch tries again, and the failure counts
			.Action("FailWhole", s => s.InFlight > 0 ? FailWhole(s) : s with { Last = Last.None })
			// a batch in flight ran out of retries: its records leave the spool, to the dead letter queue
			.Action("Exhaust", s => s.InFlight > 0 ? s with { InFlight = (byte)(s.InFlight - 1), Last = Last.DeadLettered } : s with { Last = Last.None })
			.Action("ProbeSucceeds", s => s.Probes > 0 ? s with { Ph = Ph.Closed, Probes = 0, Fails = 0, Level = 0, Last = Last.None } : s with { Last = Last.None })
			// one attempt: the frame of the probe is released, it stays on disk, and the circuit opens again with a longer backoff
			.Action("ProbeFails", s => s.Probes > 0 ? s with { Ph = Ph.Open, Probes = 0, Level = (byte)Math.Min(2, s.Level + 1), Last = Last.None } : s with { Last = Last.None })
			.Action("BackoffElapsed", s => s.Ph == Ph.Open ? s.To(Ph.HalfOpen) : s with { Last = Last.None })
			.Never("NO-LEASE-WHILE-OPEN", "An open circuit leases nothing.", (b, a) => b.Ph == Ph.Open && (a.InFlight > b.InFlight || a.Probes > b.Probes))
			.Never("LEASE-PROBE-ONLY-WHEN-HALF-OPEN", "A probe is leased only after the backoff.", (b, a) => a.Probes > b.Probes && b.Ph != Ph.HalfOpen)
			.Never("BACKLOG-NOT-DEAD-LETTERED-BY-OUTAGE", "Only a batch that was in flight can end in the dead letter queue: an outage does not move the backlog there.",
				(b, a) => a.Last == Last.DeadLettered && b.InFlight == 0)
			.Never("OPEN-THEN-HALF-OPEN", "An open circuit is half open before it closes.", (b, a) => b.Ph == Ph.Open && a.Ph == Ph.Closed)
			.Rule("OPENS-AT-THE-THRESHOLD", "The circuit opens at the failure that reaches the threshold.", "FailWhole",
				(b, a) => !(b.Ph == Ph.Closed && b.InFlight > 0 && b.Fails + 1 >= Threshold) || a.Ph == Ph.Open)
			.Rule("A-FAILED-PROBE-BACKS-OFF-LONGER", "A probe that failed opens the circuit again with a longer backoff, up to the cap.", "ProbeFails",
				(b, a) => b.Probes == 0 || (a.Ph == Ph.Open && a.Level == Math.Min(2, b.Level + 1)))
			.Rule("A-FAILED-PROBE-IS-NOT-DEAD-LETTERED", "A probe has no retries to run out of: its frame is released and stays on disk.", "ProbeFails",
				(b, a) => a.Last != Last.DeadLettered)
			.Rule("A-PROBE-THAT-SUCCEEDS-CLOSES", "A probe that succeeded closes the circuit and resets the backoff.", "ProbeSucceeds",
				(b, a) => b.Probes == 0 || (a.Ph == Ph.Closed && a.Level == 0 && a.Fails == 0))
			.Invariant("ONE-PROBE", "At most one probe batch is out.", s => s.Probes <= 1)
			.Invariant("PROBE-ONLY-WHEN-HALF-OPEN", "A probe is out only while the circuit is half open.", s => s.Probes == 0 || s.Ph == Ph.HalfOpen)
			.Reachable("CAN-OPEN", "Failures open the circuit.", s => s.Ph == Ph.Open)
			.Reachable("CAN-FINISH-IN-FLIGHT-WHILE-OPEN", "A batch leased before the circuit opened is still in flight.", s => s is { Ph: Ph.Open, InFlight: > 0 })
			.Reachable("CAN-PROBE", "The circuit is probed.", s => s.Probes == 1)
			.Reachable("CAN-BACK-OFF-TWICE", "A failed probe lengthens the backoff more than once.", s => s.Level == 2)
			.Reachable("CAN-DEAD-LETTER-WHAT-WAS-IN-FLIGHT", "A batch that ran out of retries is dead lettered.", s => s.Last == Last.DeadLettered)
			.Print(s => $"{s.Ph} fails {s.Fails} inflight {s.InFlight} probe {s.Probes} level {s.Level}{(s.Last == Last.None ? "" : "/" + s.Last)}");

	private static readonly S Initial = new(Ph.Closed, 0, 0, 0, 0, Last.None);

	private static S FailWhole(S s)
	{
		// the batch tries again: it stays in flight; the failure counts, and the circuit opens when it reaches the threshold
		var fails = (byte)Math.Min(Threshold, s.Fails + 1);
		return s.Ph == Ph.Closed && fails >= Threshold
			? s with { Ph = Ph.Open, Fails = fails, Last = Last.None }
			: s with { Fails = fails, Last = Last.None };
	}

	/// <summary>The circuit alone, which is small enough to draw.</summary>
	private readonly record struct Ring(Ph Ph, byte Level);

	private static Spec<Ring> Breaker() =>
		Spec.From(new Ring(Ph.Closed, 0))
			.Action("Trip", r => r.Ph == Ph.Closed, r => r with { Ph = Ph.Open })
			.Action("BackoffElapsed", r => r.Ph == Ph.Open, r => r with { Ph = Ph.HalfOpen })
			.Action("ProbeSucceeds", r => r.Ph == Ph.HalfOpen, _ => new Ring(Ph.Closed, 0))
			.Action("ProbeFails", r => r.Ph == Ph.HalfOpen, r => new Ring(Ph.Open, (byte)Math.Min(2, r.Level + 1)))
			.Never("OPEN-THEN-HALF-OPEN", "An open circuit is half open before it closes.", (b, a) => b.Ph == Ph.Open && a.Ph == Ph.Closed)
			.Never("BACKOFF-GROWS-ONLY-WITH-A-FAILED-PROBE", "The backoff gets longer only when a probe failed.", (b, a) => a.Level > b.Level && b.Ph != Ph.HalfOpen)
			.Never("CLOSING-RESETS-THE-BACKOFF", "A closed circuit starts over.", (b, a) => a.Ph == Ph.Closed && a.Level != 0)
			.Reachable("CAN-BACK-OFF-TWICE", "A failed probe lengthens the backoff more than once.", r => r.Level == 2)
			.Print(r => $"{r.Ph}, backoff {r.Level}");

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsHoldForTheCircuitOnItsOwn()
	{
		var report = Breaker().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var report = Model()
			.Fault("a batch is leased while the circuit is open", "Lease", (b, a) => b.Ph == Ph.Open && b.InFlight < 2 ? a with { InFlight = (byte)(b.InFlight + 1) } : a)
			.Fault("a second probe is leased", "LeaseProbe", (b, a) => b is { Ph: Ph.HalfOpen, Probes: 1 } ? a with { Probes = 2 } : a)
			.Fault("a probe is leased from a circuit that is closed", "LeaseProbe", (b, a) => b.Ph == Ph.Closed ? a with { Probes = 1 } : a)
			.Fault("a failed probe is still counted as out", "ProbeFails", (b, a) => b.Probes > 0 ? a with { Probes = b.Probes } : a)
			.Fault("an outage dead letters the backlog", "Exhaust", (b, a) => b.InFlight == 0 ? a with { Last = Last.DeadLettered } : a)
			.Fault("an open circuit closes without a probe", "BackoffElapsed", (b, a) => b.Ph == Ph.Open ? a with { Ph = Ph.Closed } : a)
			.Fault("a probe that failed is dead lettered", "ProbeFails", (b, a) => b.Probes > 0 ? a with { Last = Last.DeadLettered } : a)
			.Fault("the circuit does not open at the threshold", "FailWhole", (b, a) => b.Ph == Ph.Closed && b.InFlight > 0 && b.Fails + 1 >= Threshold ? a with { Ph = Ph.Closed } : a)
			.Fault("a failed probe does not lengthen the backoff", "ProbeFails", (b, a) => b.Probes > 0 ? a with { Level = b.Level } : a)
			.Fault("a probe that succeeded keeps the backoff", "ProbeSucceeds", (b, a) => b.Probes > 0 && b.Level > 0 ? a with { Level = b.Level } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a batch is leased while the circuit is open").Should().Be("NO-LEASE-WHILE-OPEN");
		report.CaughtBy("a second probe is leased").Should().Be("ONE-PROBE");
		report.CaughtBy("a probe is leased from a circuit that is closed").Should().Be("LEASE-PROBE-ONLY-WHEN-HALF-OPEN");
		report.CaughtBy("a failed probe is still counted as out").Should().Be("PROBE-ONLY-WHEN-HALF-OPEN");
		report.CaughtBy("an outage dead letters the backlog").Should().Be("BACKLOG-NOT-DEAD-LETTERED-BY-OUTAGE");
		report.CaughtBy("an open circuit closes without a probe").Should().Be("OPEN-THEN-HALF-OPEN");
		report.CaughtBy("a probe that failed is dead lettered").Should().Be("A-FAILED-PROBE-IS-NOT-DEAD-LETTERED");
		report.CaughtBy("the circuit does not open at the threshold").Should().Be("OPENS-AT-THE-THRESHOLD");
		report.CaughtBy("a failed probe does not lengthen the backoff").Should().Be("A-FAILED-PROBE-BACKS-OFF-LONGER");
		report.CaughtBy("a probe that succeeded keeps the backoff").Should().Be("A-PROBE-THAT-SUCCEEDS-CLOSES");
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/disk-spool.md", "spool-circuit", Breaker().Mermaid(200));
}
