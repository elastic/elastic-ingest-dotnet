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
/// The four cursors of a disk spool over two frames, as a specification: the head (end of what was appended), the read cursor (next frame
/// to lease), the commit cursor (every frame before it ended) and the checkpoint (the commit cursor, made durable). Exports end in any order,
/// so the commit cursor passes a frame only once it and every frame before it ended. A crash resets the read and commit cursors to the
/// checkpoint. Too many states to draw, so there is no diagram: the proof is the documentation.
/// </summary>
public class CursorSpecTests
{
	private enum Fr : byte { Absent, Appended, Leased, Ended }

	private enum Last : byte { Other, Crashed }

	private readonly record struct S(Fr F0, Fr F1, byte Head, byte Read, byte Commit, byte Checkpoint, Last Last)
	{
		public Fr this[int i] => i == 0 ? F0 : F1;

		public S With(int i, Fr f) => i == 0 ? this with { F0 = f, Last = Last.Other } : this with { F1 = f, Last = Last.Other };
	}

	private static readonly int[] Frames = [0, 1];

	private static Spec<S> Model() =>
		Spec.From(new S(Fr.Absent, Fr.Absent, 0, 0, 0, 0, Last.Other))
			.Action("Append", s => s.Head < 2 ? s.With(s.Head, Fr.Appended) with { Head = (byte)(s.Head + 1) } : s)
			// frames are leased in the order they were appended
			.Action("Lease", s => s.Read < s.Head && s[s.Read] == Fr.Appended ? s.With(s.Read, Fr.Leased) with { Read = (byte)(s.Read + 1) } : s)
			.Action("End", Frames, (s, i) => s[i] == Fr.Leased ? s.With(i, Fr.Ended) : s)
			.Action("Commit", s => s.Commit < s.Read && s[s.Commit] == Fr.Ended ? s with { Commit = (byte)(s.Commit + 1), Last = Last.Other } : s)
			.Action("Persist", s => s.Checkpoint < s.Commit ? s with { Checkpoint = s.Commit, Last = Last.Other } : s)
			// a crash: what the checkpoint did not pass is read from disk again
			.Action("Crash", Crash)
			.Never("CURSORS-ONLY-MOVE-FORWARD", "No cursor moves back, except the read and commit cursors when the process went away.",
				(b, a) => a.Head < b.Head || a.Checkpoint < b.Checkpoint || (a.Last != Last.Crashed && (a.Read < b.Read || a.Commit < b.Commit)))
			.Never("NO-COMMIT-PAST-A-LEASE", "The commit cursor does not pass a frame whose export still runs.",
				(b, a) => a.Commit > b.Commit && (a.Commit > 0 && a.F0 != Fr.Ended || a.Commit > 1 && a.F1 != Fr.Ended))
			.Never("LEASE-IN-ORDER", "A lease takes the next frame and no other, and marks it leased.",
				(b, a) => a.Read > b.Read && (a.Read != b.Read + 1 || b[b.Read] != Fr.Appended || a[b.Read] != Fr.Leased))
			.Rule("CRASH-RESUMES-AT-THE-CHECKPOINT", "After a crash the next frame to lease is the first one the checkpoint did not pass.", "Crash",
				(b, a) => a.Read == b.Checkpoint && a.Commit == b.Checkpoint && a.Head == b.Head)
			.Invariant("CURSORS-ARE-ORDERED", "Checkpoint, commit, read and head never pass each other: checkpoint ≤ commit ≤ read ≤ head.",
				s => s.Checkpoint <= s.Commit && s.Commit <= s.Read && s.Read <= s.Head)
			.Invariant("CURSORS-DESCRIBE-THE-FRAMES", "Before the commit cursor every frame ended, between commit and read each one is leased or ended, between read and head appended.",
				s => Describes(s))
			.Reachable("CAN-END-OUT-OF-ORDER", "The second export ends before the first.", s => s is { F0: Fr.Leased, F1: Fr.Ended })
			.Reachable("CAN-COMMIT-A-RUN", "Both frames are committed.", s => s.Commit == 2)
			.Reachable("CAN-HOLD-THE-COMMIT-BACK", "A frame that ended waits for the one before it.", s => s is { Commit: 0, F1: Fr.Ended })
			.Reachable("CAN-REPLAY-AFTER-A-CRASH", "Frames are read again after a crash.", s => s is { Last: Last.Crashed } && s.Read < s.Head)
			.Reachable("CAN-CHECKPOINT-BOTH", "The checkpoint is past both frames.", s => s.Checkpoint == 2)
			.Print(s => $"head {s.Head} read {s.Read} commit {s.Commit} checkpoint {s.Checkpoint} [{Short(s.F0)}{Short(s.F1)}]{(s.Last == Last.Crashed ? " crashed" : "")}");

	private static string Short(Fr f) => f switch { Fr.Absent => "-", Fr.Appended => "A", Fr.Leased => "L", _ => "E" };

	private static S Crash(S s)
	{
		// a frame the checkpoint did not pass is on disk and is read again, a frame it passed stays ended
		Fr Again(int i, Fr f) => i < s.Checkpoint ? f : f == Fr.Absent ? Fr.Absent : Fr.Appended;
		return s with { F0 = Again(0, s.F0), F1 = Again(1, s.F1), Read = s.Checkpoint, Commit = s.Checkpoint, Last = Last.Crashed };
	}

	private static bool Describes(S s)
	{
		for (var i = 0; i < 2; i++)
		{
			var ok = i < s.Commit ? s[i] == Fr.Ended
				: i < s.Read ? s[i] is Fr.Leased or Fr.Ended
				: i < s.Head ? s[i] == Fr.Appended
				: s[i] == Fr.Absent;
			if (!ok)
				return false;
		}
		return true;
	}

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var report = Model()
			.Fault("the commit cursor passes a frame that is still being exported", "Commit",
				(b, a) => b.Commit < b.Read && b[b.Commit] == Fr.Leased ? a with { Commit = (byte)(b.Commit + 1) } : a)
			.Fault("the checkpoint passes the commit cursor", "Persist",
				(b, a) => b.Commit < b.Read && b.Checkpoint == b.Commit ? a with { Checkpoint = (byte)(b.Commit + 1) } : a)
			.Fault("a frame is skipped when leasing", "Lease",
				(b, a) => b.Read < b.Head && b[b.Read] == Fr.Appended ? b with { Read = (byte)(b.Read + 1) } : a)
			.Fault("a frame is appended without moving the head", "Append", (b, a) => b.Head < 2 ? a with { Head = b.Head } : a)
			.Fault("a restart resumes at the head, past frames that never ended", "Crash", (b, a) => a with { Read = b.Head, Commit = b.Head })
			.Fault("a restart resumes at the commit cursor, which the checkpoint did not pass", "Crash",
				(b, a) => b.Commit > b.Checkpoint ? a with { Read = b.Commit, Commit = b.Commit } : a)
			.Fault("a restart forgets what was appended", "Crash", (b, a) => b.Head > b.Checkpoint ? a with { Head = b.Checkpoint } : a)
			.Fault("a restart forgets the checkpoint", "Crash", (b, a) => b.Checkpoint > 0 ? a with { Checkpoint = 0, Read = 0, Commit = 0 } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("the commit cursor passes a frame that is still being exported").Should().Be("NO-COMMIT-PAST-A-LEASE");
		report.CaughtBy("the checkpoint passes the commit cursor").Should().Be("CURSORS-ARE-ORDERED");
		report.CaughtBy("a frame is skipped when leasing").Should().Be("LEASE-IN-ORDER");
		report.CaughtBy("a frame is appended without moving the head").Should().Be("CURSORS-DESCRIBE-THE-FRAMES");
		report.CaughtBy("a restart resumes at the head, past frames that never ended").Should().Be("NO-COMMIT-PAST-A-LEASE");
		report.CaughtBy("a restart resumes at the commit cursor, which the checkpoint did not pass").Should().Be("CRASH-RESUMES-AT-THE-CHECKPOINT");
		report.CaughtBy("a restart forgets what was appended").Should().Be("CURSORS-ONLY-MOVE-FORWARD");
		report.CaughtBy("a restart forgets the checkpoint").Should().Be("CURSORS-ONLY-MOVE-FORWARD");
	}
}
