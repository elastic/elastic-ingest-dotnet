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
/// One batch of a disk spool, a frame, from the moment it is on disk until the checkpoint is past it, as a specification. A frame is leased
/// to an export, which ends it: acknowledged, rejected or out of retries. A frame that ended as rejected or exhausted goes to the dead letter
/// queue first, and only then does the commit cursor pass it. A crash forgets what is not in the checkpoint: the frame is on disk, so it
/// is sent again. That is at-least-once delivery, and it is why a frame can be in the dead letter queue twice.
/// </summary>
public class FrameSpecTests
{
	private enum Ph : byte { Appended, Leased, Acked, Rejected, Exhausted, Expired, Evicted, Committed }

	private enum Last : byte { Other, Crashed }

	/// <summary><paramref name="Dlq"/>: the dead letter is on disk. <paramref name="Checkpointed"/>: the checkpoint on disk is past the frame.</summary>
	private readonly record struct S(Ph Ph, bool Dlq, bool Checkpointed, Last Last)
	{
		public bool Ended => Ph is Ph.Acked or Ph.Rejected or Ph.Exhausted;

		public bool Dead => Ph is Ph.Rejected or Ph.Exhausted;

		public S To(Ph ph) => this with { Ph = ph, Last = Last.Other };
	}

	private static Spec<S> Model() =>
		Spec.From(new S(Ph.Appended, false, false, Last.Other))
			.Action("Lease", s => s.Ph == Ph.Appended ? s.To(Ph.Leased) : s)
			// the age limit is checked when a frame is about to be leased
			.Action("Expire", s => s.Ph == Ph.Appended ? s.To(Ph.Expired) : s)
			// a full disk takes a frame that was not leased
			.Action("Evict", s => s.Ph == Ph.Appended ? s.To(Ph.Evicted) : s)
			.Action("Ack", s => s.Ph == Ph.Leased ? s.To(Ph.Acked) : s)
			.Action("Reject", s => s.Ph == Ph.Leased ? s.To(Ph.Rejected) : s)
			.Action("Exhaust", s => s.Ph == Ph.Leased ? s.To(Ph.Exhausted) : s)
			.Action("DeadLetter", s => s.Dead && !s.Dlq ? s with { Dlq = true, Last = Last.Other } : s)
			// the commit cursor passes a frame that ended, with its dead letter on disk
			.Action("Commit", s => (s.Ph is Ph.Acked or Ph.Expired or Ph.Evicted) || (s.Dead && s.Dlq) ? s.To(Ph.Committed) : s)
			.Action("Persist", s => s is { Ph: Ph.Committed, Checkpointed: false } ? s with { Checkpointed = true, Last = Last.Other } : s)
			// the process went away: what the checkpoint did not pass is read from disk again, a frame whose segment was evicted is gone
			.Action("Crash", s => s.Checkpointed || s.Ph == Ph.Evicted ? s with { Last = Last.Crashed } : s with { Ph = Ph.Appended, Last = Last.Crashed })
			.Never("NO-COMMIT-PAST-A-LEASE", "The commit cursor does not pass a frame whose export is still running.",
				(b, a) => a.Ph == Ph.Committed && b.Ph is Ph.Appended or Ph.Leased)
			.Never("DEAD-LETTER-BEFORE-COMMIT", "A frame that was rejected or ran out of retries is committed only once its dead letter is on disk.",
				(b, a) => a.Ph == Ph.Committed && b.Dead && !b.Dlq)
			.Never("END-EXACTLY-ONCE-PER-RUN", "A lease ends once: an ended frame does not end again as something else.",
				(b, a) => b.Ended && a.Ended && a.Ph != b.Ph)
			.Never("DEAD-LETTER-ONLY-WHAT-FAILED", "Only a frame that was rejected or ran out of retries has a dead letter.",
				(b, a) => a.Dlq && !b.Dlq && !b.Dead)
			.Never("CHECKPOINT-IS-FINAL", "Once the checkpoint on disk is past a frame it stays past it, whatever happens.", (b, a) => b.Checkpointed && !a.Checkpointed)
			.Never("CHECKPOINT-ONLY-PASSES-COMMITTED", "The checkpoint is past a frame only once it was committed.", (b, a) => a.Checkpointed && !b.Checkpointed && b.Ph != Ph.Committed)
			.Rule("CRASH-REPLAYS-WHAT-THE-CHECKPOINT-DID-NOT-PASS", "A crash leaves a frame that is not checkpointed to be sent again, unless its segment was evicted.", "Crash",
				(b, a) => b.Checkpointed || b.Ph == Ph.Evicted || a.Ph == Ph.Appended)
			.Rule("CRASH-KEEPS-THE-DEAD-LETTER", "The dead letter is on disk, a crash does not take it.", "Crash", (b, a) => a.Dlq == b.Dlq)
			.Reachable("CAN-BE-ACKED-AND-CHECKPOINTED", "A frame is sent, acknowledged, committed and checkpointed.", s => s is { Ph: Ph.Committed, Checkpointed: true, Dlq: false })
			.Reachable("CAN-BE-DEAD-LETTERED", "A frame that was rejected reaches the dead letter queue and is committed.", s => s is { Ph: Ph.Committed, Dlq: true })
			.Reachable("CAN-BE-SENT-AGAIN", "A frame is sent again after a crash.", s => s is { Ph: Ph.Appended, Last: Last.Crashed })
			.Reachable("CAN-BE-DEAD-LETTERED-TWICE", "A frame whose dead letter is on disk is sent again after a crash: at-least-once.", s => s is { Ph: Ph.Appended, Dlq: true })
			.Reachable("CAN-EXPIRE", "A frame older than the age limit is committed without being sent.", s => s.Ph == Ph.Expired)
			.Reachable("CAN-BE-EVICTED", "A full disk takes a frame that was not sent.", s => s.Ph == Ph.Evicted)
			.Terminal(s => s.Checkpointed)
			.Print(s => $"{s.Ph}{(s.Dlq ? "+dlq" : "")}{(s.Checkpointed ? "/checkpointed" : "")}{(s.Last == Last.Crashed ? "/crashed" : "")}");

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
			.Fault("a frame is committed while its export runs", "Commit", (b, a) => b.Ph == Ph.Leased ? a with { Ph = Ph.Committed } : a)
			.Fault("a frame is committed before its dead letter is on disk", "Commit", (b, a) => b.Dead && !b.Dlq ? a with { Ph = Ph.Committed } : a)
			.Fault("an acknowledged frame is rejected afterwards", "Reject", (b, a) => b.Ph == Ph.Acked ? a with { Ph = Ph.Rejected } : a)
			.Fault("an acknowledged frame is dead lettered", "DeadLetter", (b, a) => b.Ph == Ph.Acked ? a with { Dlq = true } : a)
			.Fault("a checkpoint is forgotten", "Crash", (b, a) => b.Checkpointed ? a with { Checkpointed = false } : a)
			.Fault("the checkpoint passes a frame that was not committed", "Persist", (b, a) => b.Ph == Ph.Acked ? a with { Checkpointed = true } : a)
			.Fault("a crash forgets a frame that was not checkpointed", "Crash", (b, a) => b is { Checkpointed: false, Ph: Ph.Committed } ? a with { Ph = Ph.Committed } : a)
			.Fault("a crash takes the dead letter with it", "Crash", (b, a) => b.Dlq ? a with { Dlq = false } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a frame is committed while its export runs").Should().Be("NO-COMMIT-PAST-A-LEASE");
		report.CaughtBy("a frame is committed before its dead letter is on disk").Should().Be("DEAD-LETTER-BEFORE-COMMIT");
		report.CaughtBy("an acknowledged frame is rejected afterwards").Should().Be("END-EXACTLY-ONCE-PER-RUN");
		report.CaughtBy("an acknowledged frame is dead lettered").Should().Be("DEAD-LETTER-ONLY-WHAT-FAILED");
		report.CaughtBy("a checkpoint is forgotten").Should().Be("CHECKPOINT-IS-FINAL");
		report.CaughtBy("the checkpoint passes a frame that was not committed").Should().Be("CHECKPOINT-ONLY-PASSES-COMMITTED");
		report.CaughtBy("a crash forgets a frame that was not checkpointed").Should().Be("CRASH-REPLAYS-WHAT-THE-CHECKPOINT-DID-NOT-PASS");
		report.CaughtBy("a crash takes the dead letter with it").Should().Be("CRASH-KEEPS-THE-DEAD-LETTER");
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/disk-spool.md", "spool-frame", Model().Mermaid(200));
}
