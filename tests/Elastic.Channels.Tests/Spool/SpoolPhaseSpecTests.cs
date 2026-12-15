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
/// The life of a disk spool, as a specification, once for each thing it can do when the disk is full: wait, evict the oldest segment, or
/// not persist the batch. The mode is a transition of the model and not a flag the rest of the code looks at. A spool recovers what is on
/// disk before it opens, writes its final checkpoint before it closes, and a spool that hit an IO error falls back to memory and reports:
/// it does not recover by itself, a new spool does that on the next start.
/// </summary>
public class SpoolPhaseSpecTests
{
	private enum Ph : byte { Created, Recovering, Open, Full, Closing, Closed, Faulted }

	/// <summary>What the last append was told.</summary>
	private enum Answer : byte { None, Persisted, Waits, NotDurable, Refused }

	public enum Mode : byte { Wait, DropOldest, DropNewest }

	private readonly record struct S(Ph Ph, bool Flushed, Answer Last)
	{
		public S To(Ph ph) => this with { Ph = ph, Last = Answer.None };
	}

	private static Spec<S> Model(Mode mode) =>
		Spec.From(new S(Ph.Created, false, Answer.None))
			.Action("Start", s => s.Ph == Ph.Created ? s.To(Ph.Recovering) : s)
			.Action("Recovered", s => s.Ph == Ph.Recovering ? s.To(Ph.Open) : s)
			.Action("RecoveryFails", s => s.Ph == Ph.Recovering ? s.To(Ph.Faulted) : s)
			.Action("DiskFull", s => s.Ph == Ph.Open ? s.To(Ph.Full) : s)
			// a segment was deleted: the checkpoint passed it
			.Action("Room", s => s.Ph == Ph.Full ? s.To(Ph.Open) : s)
			.Action("IoError", s => s.Ph is Ph.Open or Ph.Full ? s.To(Ph.Faulted) : s)
			.Action("Append", s => Append(s, mode))
			// disposed while recovering: nothing was opened, there is nothing to flush
			.Action("Close", s => s.Ph switch
			{
				Ph.Open or Ph.Full => s.To(Ph.Closing),
				Ph.Recovering or Ph.Faulted => s.To(Ph.Closed),
				_ => s
			})
			.Action("Flush", s => s is { Ph: Ph.Closing, Flushed: false } ? s with { Flushed = true, Last = Answer.None } : s)
			.Action("Closed", s => s is { Ph: Ph.Closing, Flushed: true } ? s.To(Ph.Closed) : s)
			.Never("PERSIST-ONLY-WITH-ROOM", "A batch is persisted only when the spool is open, or full and able to evict.",
				(b, a) => a.Last == Answer.Persisted && !(b.Ph == Ph.Open || (b.Ph == Ph.Full && mode == Mode.DropOldest)))
			.Never("NOT-DURABLE-ONLY-WHEN-IT-CANNOT-BE-HELD", "A batch is exported from memory only when the spool fell back to memory, or is full and told not to wait.",
				(b, a) => a.Last == Answer.NotDurable && !(b.Ph == Ph.Faulted || (b.Ph == Ph.Full && mode == Mode.DropNewest)))
			.Rule("A-FULL-SPOOL-DOES-WHAT-ITS-MODE-SAYS", "A batch that arrives at a full spool waits, evicts or is not persisted, as configured.", "Append",
				(b, a) => b.Ph != Ph.Full || a.Last == mode switch { Mode.Wait => Answer.Waits, Mode.DropOldest => Answer.Persisted, _ => Answer.NotDurable })
			.Rule("WRITES-WAIT-FOR-RECOVERY", "A batch that arrives while the spool recovers waits in the inbound buffer.", "Append",
				(b, a) => b.Ph != Ph.Recovering || a.Last == Answer.Waits)
			.Rule("NO-APPEND-AFTER-CLOSE", "A spool that is closing or closed refuses batches.", "Append",
				(b, a) => b.Ph is not (Ph.Closing or Ph.Closed) || a.Last == Answer.Refused)
			.Never("OPEN-ONLY-AFTER-RECOVERY", "The spool opens from recovering, or comes back from full.", (b, a) => a.Ph == Ph.Open && b.Ph is not (Ph.Recovering or Ph.Open or Ph.Full))
			.Never("FAULTED-DOES-NOT-RECOVER", "A spool that hit an IO error stays out of service until it is closed.", (b, a) => b.Ph == Ph.Faulted && a.Ph is not (Ph.Faulted or Ph.Closed))
			.Never("CLOSED-IS-FINAL", "A closed spool stays closed.", (b, a) => b.Ph == Ph.Closed && a.Ph != Ph.Closed)
			.Never("CLOSE-WRITES-THE-FINAL-CHECKPOINT", "A spool that was open closes only after its final checkpoint.", (b, a) => b.Ph == Ph.Closing && a.Ph == Ph.Closed && !b.Flushed)
			.Reachable("CAN-BE-OPEN", "A spool recovers and opens.", s => s.Ph == Ph.Open)
			.Reachable("CAN-BE-FULL", "A spool can be full.", s => s.Ph == Ph.Full)
			.Reachable("CAN-PERSIST", "A batch is persisted.", s => s.Last == Answer.Persisted)
			.Reachable("CAN-WAIT-FOR-RECOVERY", "A batch waits for the recovery.", s => s is { Ph: Ph.Recovering, Last: Answer.Waits })
			.Reachable("CAN-FALL-BACK-TO-MEMORY", "A faulted spool exports from memory.", s => s is { Ph: Ph.Faulted, Last: Answer.NotDurable })
			.Reachable("CAN-CLOSE-CLEANLY", "A spool flushes and closes.", s => s is { Ph: Ph.Closed, Flushed: true })
			.Terminal(s => s.Ph == Ph.Closed)
			.Print(s => $"{s.Ph}{(s.Flushed ? "/flushed" : "")}{(s.Last == Answer.None ? "" : "/" + s.Last)}");

	private static S Append(S s, Mode mode) => s.Ph switch
	{
		Ph.Open => s with { Last = Answer.Persisted },
		Ph.Full => mode switch
		{
			Mode.Wait => s with { Last = Answer.Waits },
			// the oldest sealed segment is evicted: there is room again
			Mode.DropOldest => s with { Ph = Ph.Open, Last = Answer.Persisted },
			_ => s with { Last = Answer.NotDurable }
		},
		Ph.Recovering or Ph.Created => s with { Last = Answer.Waits },
		Ph.Faulted => s with { Last = Answer.NotDurable },
		_ => s with { Last = Answer.Refused }
	};

	[Test]
	[Arguments(Mode.Wait)]
	[Arguments(Mode.DropOldest)]
	[Arguments(Mode.DropNewest)]
	public void TheRequirementsHoldOnEveryReachableState(Mode mode)
	{
		var report = Model(mode).Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var report = Model(Mode.Wait)
			.Fault("a full spool persists", "Append", (b, a) => b.Ph == Ph.Full ? a with { Last = Answer.Persisted } : a)
			.Fault("a full spool drops the batch although it was told to wait", "Append", (b, a) => b.Ph == Ph.Full ? a with { Last = Answer.NotDurable } : a)
			.Fault("a batch is persisted while recovering", "Append", (b, a) => b.Ph == Ph.Recovering ? a with { Last = Answer.Persisted } : a)
			.Fault("a closed spool takes a batch", "Append", (b, a) => b.Ph == Ph.Closed ? a with { Last = Answer.Persisted } : a)
			.Fault("a spool opens before it recovered", "Start", (b, a) => b.Ph == Ph.Created ? a with { Ph = Ph.Open } : a)
			.Fault("a faulted spool puts itself back in service", "Recovered", (b, a) => b.Ph == Ph.Faulted ? a with { Ph = Ph.Open } : a)
			.Fault("a closed spool starts again", "Start", (b, a) => b.Ph == Ph.Closed ? a with { Ph = Ph.Recovering } : a)
			.Fault("a spool closes without its final checkpoint", "Closed", (b, a) => b is { Ph: Ph.Closing, Flushed: false } ? a with { Ph = Ph.Closed } : a)
			.Fault("a faulted spool starts recovering again", "Start", (b, a) => b.Ph == Ph.Faulted ? a with { Ph = Ph.Recovering } : a)
			.Fault("a full spool refuses the batch", "Append", (b, a) => b.Ph == Ph.Full ? a with { Last = Answer.Refused } : a)
			.Fault("a closing spool takes a batch and waits for it", "Append", (b, a) => b.Ph == Ph.Closing ? a with { Last = Answer.Waits } : a)
			.Fault("a batch that arrives while recovering is refused", "Append", (b, a) => b.Ph == Ph.Recovering ? a with { Last = Answer.Refused } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a full spool persists").Should().Be("PERSIST-ONLY-WITH-ROOM");
		report.CaughtBy("a full spool drops the batch although it was told to wait").Should().Be("NOT-DURABLE-ONLY-WHEN-IT-CANNOT-BE-HELD");
		report.CaughtBy("a batch is persisted while recovering").Should().Be("PERSIST-ONLY-WITH-ROOM");
		report.CaughtBy("a closed spool takes a batch").Should().Be("PERSIST-ONLY-WITH-ROOM");
		report.CaughtBy("a spool opens before it recovered").Should().Be("OPEN-ONLY-AFTER-RECOVERY");
		report.CaughtBy("a faulted spool puts itself back in service").Should().Be("OPEN-ONLY-AFTER-RECOVERY");
		report.CaughtBy("a faulted spool starts recovering again").Should().Be("FAULTED-DOES-NOT-RECOVER");
		report.CaughtBy("a full spool refuses the batch").Should().Be("A-FULL-SPOOL-DOES-WHAT-ITS-MODE-SAYS");
		report.CaughtBy("a closing spool takes a batch and waits for it").Should().Be("NO-APPEND-AFTER-CLOSE");
		report.CaughtBy("a closed spool starts again").Should().Be("CLOSED-IS-FINAL");
		report.CaughtBy("a spool closes without its final checkpoint").Should().Be("CLOSE-WRITES-THE-FINAL-CHECKPOINT");
		report.CaughtBy("a batch that arrives while recovering is refused").Should().Be("WRITES-WAIT-FOR-RECOVERY");
	}

	// the diagram is the default mode: the others change what a batch is told at a full spool, and nothing else
	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/disk-spool.md", "spool-phase", Model(Mode.Wait).Mermaid(200));
}
