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
/// The segment files of a disk spool, as a specification: two segments, in the order they are opened, which is what a roll over needs.
/// A segment is opened, sealed when it is full, and deleted once the checkpoint on disk is past its end. Recovery seals the segment
/// that was active when the process went away, cutting its torn tail, and deletes what the checkpoint already passed. A full disk evicts
/// the oldest sealed segment, and a segment that cannot be read is quarantined, never deleted. There is no implementation yet:
/// the model is proved on its whole state space and the faults it must catch are named, the conformance check arrives with the spool.
/// </summary>
public class SegmentSpecTests
{
	private enum P : byte { Absent, Active, Sealed, Deleted, Evicted, Quarantined }

	/// <summary>The last thing that happened to the spool as a whole: only recovery may cut bytes.</summary>
	private enum Last : byte { Other, Recovered }

	/// <summary>One segment file. <paramref name="Cut"/> says bytes were removed from its end.</summary>
	private readonly record struct Seg(P P, bool Cut)
	{
		public bool Present => P is P.Active or P.Sealed;
		public bool Gone => P is P.Deleted or P.Evicted or P.Quarantined;
	}

	/// <summary><paramref name="Past"/> is the number of segments, from the oldest, that the checkpoint on disk is past.</summary>
	private readonly record struct S(Seg A, Seg B, byte Past, Last Last)
	{
		public Seg this[int i] => i == 0 ? A : B;

		public S With(int i, Seg seg) => i == 0 ? this with { A = seg, Last = Last.Other } : this with { B = seg, Last = Last.Other };

		public bool AnyActive => A.P == P.Active || B.P == P.Active;

		// a segment that is not sealed or active any more, or was never opened, has nothing older that is still on its way
		public bool OlderStillHeld(int i) => i == 1 && A.Present;
	}

	private static readonly int[] Both = [0, 1];

	private static Spec<S> Model() =>
		Spec.From(new S(new Seg(P.Absent, false), new Seg(P.Absent, false), 0, Last.Other))
			// one active segment at a time, and the second only after the first was opened
			.Action("Open", Both, (s, i) => s[i].P == P.Absent && !s.AnyActive && (i == 0 || s.A.P != P.Absent) ? s.With(i, s[i] with { P = P.Active }) : s)
			.Action("Seal", Both, (s, i) => s[i].P == P.Active ? s.With(i, s[i] with { P = P.Sealed }) : s)
			// the checkpoint on disk moves over the oldest segment once that segment is not written to any more
			.Action("Persist", s => s.Past < 2 && s[s.Past].P is P.Sealed or P.Evicted or P.Quarantined ? s with { Past = (byte)(s.Past + 1), Last = Last.Other } : s)
			.Action("Delete", Both, (s, i) => s[i].P == P.Sealed && i < s.Past ? s.With(i, s[i] with { P = P.Deleted }) : s)
			// a full disk, or the age limit, takes the oldest sealed segment, whatever the checkpoint says
			.Action("Evict", Both, (s, i) => s[i].P == P.Sealed && !s.OlderStillHeld(i) ? s.With(i, s[i] with { P = P.Evicted }) : s)
			.Action("Quarantine", Both, (s, i) => s[i].P == P.Sealed && i >= s.Past ? s.With(i, s[i] with { P = P.Quarantined }) : s)
			// the process went away and came back: the active segment is sealed with its tail cut, what the checkpoint passed is deleted
			.Action("Recover", s => Recover(s))
			.Invariant("ONE-ACTIVE", "At most one segment is written to.", s => !(s.A.P == P.Active && s.B.P == P.Active))
			.Invariant("OPEN-IN-ORDER", "The second segment exists only after the first one.", s => s.B.P == P.Absent || s.A.P != P.Absent)
			.Never("NO-DELETE-BEFORE-DURABLE-CHECKPOINT", "A segment is deleted only once the checkpoint on disk is past its end.",
				(b, a) => (a.A.P == P.Deleted && b.A.P != P.Deleted && b.Past < 1) || (a.B.P == P.Deleted && b.B.P != P.Deleted && b.Past < 2))
			.Never("TRUNCATE-ONLY-THE-TAIL", "Only the segment that was active when the process went away loses bytes.",
				(b, a) => (a.A.Cut && !b.A.Cut && b.A.P != P.Active) || (a.B.Cut && !b.B.Cut && b.B.P != P.Active))
			.Never("CUT-ONLY-BY-RECOVERY", "Bytes are removed only while recovering.", (b, a) => a.Last != Last.Recovered && ((a.A.Cut && !b.A.Cut) || (a.B.Cut && !b.B.Cut)))
			.Never("EVICT-OLDEST-FIRST", "A segment is evicted only when no older one is still held.", (b, a) => a.B.P == P.Evicted && b.B.P != P.Evicted && b.A.Present)
			.Never("QUARANTINE-KEEPS-THE-FILE", "A segment that cannot be read stays where it is for someone to look at.",
				(b, a) => (b.A.P == P.Quarantined && a.A.P != P.Quarantined) || (b.B.P == P.Quarantined && a.B.P != P.Quarantined))
			.Never("GONE-IS-FINAL", "A deleted or evicted segment does not come back.",
				(b, a) => (b.A.P is P.Deleted or P.Evicted && a.A.P != b.A.P) || (b.B.P is P.Deleted or P.Evicted && a.B.P != b.B.P))
			.Never("CHECKPOINT-NEVER-GOES-BACK", "The checkpoint on disk only moves forward.", (b, a) => a.Past < b.Past)
			.Never("CHECKPOINT-ONLY-PASSES-WHAT-IS-DONE", "The checkpoint is not past a segment that is still written to, or not opened.",
				(b, a) => a.Past > b.Past && (b[b.Past].P is P.Active or P.Absent))
			.Reachable("CAN-ROLL-OVER", "A segment is sealed and the next one active.", s => s.A.P == P.Sealed && s.B.P == P.Active)
			.Reachable("CAN-DELETE", "A consumed segment is deleted while the next one is written to.", s => s.A.P == P.Deleted && s.B.P == P.Active)
			.Reachable("CAN-EVICT", "The oldest segment is evicted.", s => s.A.P == P.Evicted)
			.Reachable("CAN-QUARANTINE", "A segment can be quarantined.", s => s.A.P == P.Quarantined)
			.Reachable("CAN-CUT-THE-TAIL", "Recovery cuts the tail of the segment that was active.", s => s.A.Cut)
			.Print(s => $"{Show(s.A)}|{Show(s.B)}|past {s.Past}");

	/// <summary>One segment on its own, which is small enough to draw. <paramref name="Past"/> says the checkpoint on disk is past its end.</summary>
	private readonly record struct One(P P, bool Cut, bool Past);

	private static Spec<One> Single() =>
		Spec.From(new One(P.Absent, false, false))
			.Action("Open", s => s.P == P.Absent, s => s with { P = P.Active })
			.Action("Seal", s => s.P == P.Active, s => s with { P = P.Sealed })
			.Action("Persist", s => !s.Past && s.P is P.Sealed or P.Evicted or P.Quarantined, s => s with { Past = true })
			.Action("Delete", s => s is { P: P.Sealed, Past: true }, s => s with { P = P.Deleted })
			.Action("Evict", s => s.P == P.Sealed, s => s with { P = P.Evicted })
			.Action("Quarantine", s => s is { P: P.Sealed, Past: false }, s => s with { P = P.Quarantined })
			// the process went away and came back: the segment that was written to is sealed with its tail cut, what the checkpoint passed is deleted
			.Action("Recover", s => s.P == P.Active || s is { P: P.Sealed, Past: true }, s => s.P == P.Active ? s with { P = P.Sealed, Cut = true } : s with { P = P.Deleted })
			.Never("NO-DELETE-BEFORE-DURABLE-CHECKPOINT", "A segment is deleted only once the checkpoint on disk is past its end.",
				(b, a) => a.P == P.Deleted && b.P != P.Deleted && !b.Past)
			.Never("TRUNCATE-ONLY-THE-TAIL", "Only a segment that was written to when the process went away loses bytes.", (b, a) => a.Cut && !b.Cut && b.P != P.Active)
			.Never("QUARANTINE-KEEPS-THE-FILE", "A segment that cannot be read stays where it is for someone to look at.", (b, a) => b.P == P.Quarantined && a.P != P.Quarantined)
			.Never("GONE-IS-FINAL", "A deleted or evicted segment does not come back.", (b, a) => b.P is P.Deleted or P.Evicted && a.P != b.P)
			.Never("CHECKPOINT-NEVER-GOES-BACK", "The checkpoint on disk only moves forward.", (b, a) => b.Past && !a.Past)
			.Never("CHECKPOINT-ONLY-PASSES-WHAT-IS-DONE", "The checkpoint is not past a segment that is still written to, or not opened.",
				(b, a) => a.Past && !b.Past && b.P is P.Active or P.Absent)
			.Reachable("CAN-BE-CONSUMED", "A segment is written, sealed, passed by the checkpoint and deleted.", s => s.P == P.Deleted && !s.Cut)
			.Reachable("CAN-BE-EVICTED", "A sealed segment is evicted by a full disk or its age.", s => s.P == P.Evicted)
			.Reachable("CAN-BE-QUARANTINED", "A segment that cannot be read is quarantined.", s => s.P == P.Quarantined)
			.Reachable("CAN-BE-CUT", "Recovery cuts the torn tail of the segment that was written to.", s => s is { P: P.Sealed, Cut: true })
			.Terminal(s => s.P is P.Deleted or P.Evicted or P.Quarantined)
			.Print(s => s.P == P.Absent ? "Absent" : $"{s.P}{(s.Cut ? "+cut" : "")}{(s.Past ? "/past" : "")}");

	private static string Show(Seg seg) => seg.P == P.Absent ? "-" : seg.P + (seg.Cut ? "+cut" : "");

	private static S Recover(S s)
	{
		var a = s.A;
		var b = s.B;
		if (a.P == P.Active)
			a = a with { P = P.Sealed, Cut = true };
		if (b.P == P.Active)
			b = b with { P = P.Sealed, Cut = true };
		if (a.P == P.Sealed && s.Past > 0)
			a = a with { P = P.Deleted };
		if (b.P == P.Sealed && s.Past > 1)
			b = b with { P = P.Deleted };
		return s with { A = a, B = b, Last = Last.Recovered };
	}

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().BeGreaterThan(20);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsHoldForOneSegmentOnItsOwn()
	{
		var report = Single().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var report = Model()
			.Fault("a segment is deleted before the checkpoint is past it", "Delete",
				(b, a) => b.A.P == P.Sealed && b.Past == 0 ? a with { A = a.A with { P = P.Deleted } } : a)
			.Fault("a second segment is written to", "Open",
				(b, a) => b.A.P == P.Active && b.B.P == P.Absent ? a with { B = new Seg(P.Active, false) } : a)
			.Fault("the second segment is opened before the first", "Open",
				(b, a) => b is { A.P: P.Absent, B.P: P.Absent } && a.A.P == P.Absent ? a with { B = new Seg(P.Active, false) } : a)
			.Fault("recovery cuts a sealed segment", "Recover",
				(b, a) => b.A.P == P.Sealed && b.Past == 0 ? a with { A = a.A with { Cut = true } } : a)
			.Fault("sealing a segment cuts it", "Seal",
				(b, a) => b.A.P == P.Active ? a with { A = a.A with { Cut = true } } : a)
			.Fault("a newer segment is evicted before an older one", "Evict",
				(b, a) => b.A.P == P.Sealed && b.B.P == P.Sealed ? a with { B = a.B with { P = P.Evicted } } : a)
			.Fault("recovery puts a quarantined segment back in service", "Recover",
				(b, a) => b.A.P == P.Quarantined ? a with { A = a.A with { P = P.Sealed } } : a)
			.Fault("a deleted segment is opened again", "Open",
				(b, a) => b.A.P == P.Deleted && !b.AnyActive ? a with { A = a.A with { P = P.Active } } : a)
			.Fault("recovery forgets the checkpoint", "Recover", (b, a) => b.Past > 0 ? a with { Past = 0 } : a)
			.Fault("the checkpoint passes the segment being written", "Persist",
				(b, a) => b.Past == 0 && b.A.P == P.Active ? a with { Past = 1 } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a segment is deleted before the checkpoint is past it").Should().Be("NO-DELETE-BEFORE-DURABLE-CHECKPOINT");
		report.CaughtBy("a second segment is written to").Should().Be("ONE-ACTIVE");
		report.CaughtBy("the second segment is opened before the first").Should().Be("OPEN-IN-ORDER");
		report.CaughtBy("recovery cuts a sealed segment").Should().Be("TRUNCATE-ONLY-THE-TAIL");
		report.CaughtBy("sealing a segment cuts it").Should().Be("CUT-ONLY-BY-RECOVERY");
		report.CaughtBy("a newer segment is evicted before an older one").Should().Be("EVICT-OLDEST-FIRST");
		report.CaughtBy("recovery puts a quarantined segment back in service").Should().Be("QUARANTINE-KEEPS-THE-FILE");
		report.CaughtBy("a deleted segment is opened again").Should().Be("GONE-IS-FINAL");
		report.CaughtBy("recovery forgets the checkpoint").Should().Be("CHECKPOINT-NEVER-GOES-BACK");
		report.CaughtBy("the checkpoint passes the segment being written").Should().Be("CHECKPOINT-ONLY-PASSES-WHAT-IS-DONE");
	}

	// the diagram is the one segment: two do not fit in a drawing, and the ordering requirements are proved above
	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/disk-spool.md", "spool-segment", Single().Mermaid(200));
}
