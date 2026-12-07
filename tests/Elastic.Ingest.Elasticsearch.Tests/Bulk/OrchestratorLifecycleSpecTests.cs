// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// The lifecycle of a sync orchestrator as a specification: a pure transition system over an immutable state, the requirements it must
/// meet, a proof that they hold on every reachable state, and a check that <see cref="OrchestratorLifecycle"/> takes every transition the
/// model has and agrees on each.
/// </summary>
public class OrchestratorLifecycleSpecTests
{
	/// <summary>What the last call did: it returned, or threw the exception a caller sees.</summary>
	private enum Last : byte { Returned, InvalidOperation, ObjectDisposed }

	private readonly record struct S(OrchestratorState State, bool Disposed, Last Last)
	{
		public S Step(OrchestratorState to) => this with { State = to, Last = Last.Returned };
		public S Refused(Last how) => this with { Last = how };

		public S BeginStart() => State == OrchestratorState.NotStarted ? Step(OrchestratorState.Starting) : Refused(Last.InvalidOperation);

		public S BeginComplete() =>
			Disposed ? Refused(Last.ObjectDisposed)
			: State is OrchestratorState.Started or OrchestratorState.Interrupted ? Step(OrchestratorState.Completing)
			: Refused(Last.InvalidOperation);

		public S EnsureStarted() => State is OrchestratorState.Started or OrchestratorState.Completing or OrchestratorState.Completed
			? this with { Last = Last.Returned }
			: Refused(Last.InvalidOperation);
	}

	private static Spec<S> Model() =>
		Spec.From(new S(OrchestratorState.NotStarted, false, Last.Returned))
			.Action("BeginStart", s => s.BeginStart())
			.Action("StartSucceeds", s => s.State == OrchestratorState.Starting, s => s.Step(OrchestratorState.Started))
			.Action("StartThrows", s => s.State == OrchestratorState.Starting, s => s.Step(OrchestratorState.Failed))
			.Action("BeginComplete", s => s.BeginComplete())
			.Action("CompleteReturnsTrue", s => s.State == OrchestratorState.Completing, s => s.Step(OrchestratorState.Completed))
			.Action("CompleteReturnsFalse", s => s.State == OrchestratorState.Completing, s => s.Step(OrchestratorState.Started))
			.Action("CompleteFailsAfterItChangedTheCluster", s => s.State == OrchestratorState.Completing, s => s.Step(OrchestratorState.Interrupted))
			.Action("Write", s => s.EnsureStarted())
			.Action("Dispose", s => s with { Disposed = true, Last = Last.Returned })
			.Never("COMPLETED-IS-FINAL", "After a completion succeeded the documents of the run are final: nothing leaves Completed.",
				(b, a) => b.State == OrchestratorState.Completed && a.State != OrchestratorState.Completed)
			.Never("FAILED-IS-FINAL", "A start that failed is final: the channels are gone.",
				(b, a) => b.State == OrchestratorState.Failed && a.State != OrchestratorState.Failed)
			.Never("START-ONCE", "StartAsync runs once.",
				(b, a) => b.State != a.State && b.State != OrchestratorState.NotStarted && a.State == OrchestratorState.Starting)
			.Never("COMPLETE-FROM-STARTED", "A completion only begins on a started orchestrator that is not completing, not completed and not disposed.",
				(b, a) => b.State is not (OrchestratorState.Started or OrchestratorState.Interrupted or OrchestratorState.Completing) && a.State == OrchestratorState.Completing)
			.Never("DISPOSED-NEVER-COMPLETES", "A disposed orchestrator never reaches the cluster: it cannot begin a completion.",
				(b, a) => b is { Disposed: true, State: OrchestratorState.Started or OrchestratorState.Interrupted } && a.State == OrchestratorState.Completing)
			.Never("DISPOSE-IS-NOT-UNDONE", "Dispose is not undone.", (b, a) => b.Disposed && !a.Disposed)
			.Never("INTERRUPTED-ONLY-RESUMES", "An interrupted completion leaves Interrupted only by resuming: the steps it did are not undone and not abandoned.",
				(b, a) => b.State == OrchestratorState.Interrupted && a.State != OrchestratorState.Interrupted && a.State != OrchestratorState.Completing)
			.Rule("NO-WRITE-AFTER-COMMIT", "Once a completion changed the cluster, writes are refused until it is resumed.",
				"Write", (b, a) => b.State != OrchestratorState.Interrupted || a.Last == Last.InvalidOperation)
			.Rule("COMPLETING-ENDS-STARTED-OR-COMPLETED", "A completion that returned false can be repeated, one that returned true cannot.",
				"CompleteReturnsFalse", (b, a) => a.State == OrchestratorState.Started)
			.Rule("COMPLETION-RETURNS-TRUE", "A completion that returned true is final.", "CompleteReturnsTrue", (b, a) => a.State == OrchestratorState.Completed)
			.Reachable("CAN-COMPLETE", "An orchestrator can be completed.", s => s.State == OrchestratorState.Completed)
			.Reachable("CAN-RESUME", "A completion that failed after it changed the cluster can be resumed.", s => s is { State: OrchestratorState.Interrupted, Disposed: false })
			.Reachable("CAN-RETRY-COMPLETE", "A completion that did not drain can be repeated.", s => s is { State: OrchestratorState.Started, Last: Last.Returned, Disposed: false })
			.Reachable("START-CAN-FAIL", "A start can fail.", s => s.State == OrchestratorState.Failed)
			.Reachable("COMPLETE-DISPOSED-REFUSED", "Completing a disposed orchestrator throws ObjectDisposedException.", s => s.Last == Last.ObjectDisposed)
			.Print(s => $"{s.State}{(s.Disposed ? "+disposed" : "")}/{s.Last}");

	private static bool Apply(OrchestratorLifecycle l, Transition<S> t)
	{
		var thrown = Last.Returned;
		try
		{
			switch (t.Action)
			{
				case "BeginStart": l.BeginStart(); break;
				case "StartSucceeds": l.MarkStarted(); break;
				case "StartThrows": l.MarkFailed(); break;
				case "BeginComplete": l.BeginComplete(nameof(OrchestratorLifecycleSpecTests)); break;
				case "CompleteReturnsTrue": l.EndComplete(true); break;
				case "CompleteReturnsFalse": l.EndComplete(false); break;
				case "CompleteFailsAfterItChangedTheCluster": l.EndComplete(false, true); break;
				case "Write": l.EnsureStarted(); break;
				case "Dispose": l.MarkDisposed(); break;
				default: throw new InvalidOperationException(t.Action);
			}
		}
		catch (ObjectDisposedException)
		{
			thrown = Last.ObjectDisposed;
		}
		catch (InvalidOperationException)
		{
			thrown = Last.InvalidOperation;
		}
		return l.State == t.After.State && l.IsDisposed == t.After.Disposed && thrown == t.After.Last;
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/state-machines.md", "orchestrator-lifecycle", Model().Mermaid(200));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().BeGreaterThan(10);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheImplementationTakesEveryTransitionOfTheModel()
	{
		var report = Model().ConformExhaustive(() => new OrchestratorLifecycle(), Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var spec = Model()
			.Fault("a completion succeeded twice", (b, a) => b.State == OrchestratorState.Completed && a.Last == Last.InvalidOperation,
				(b, a) => b.State == OrchestratorState.Completed ? a with { State = OrchestratorState.Completing, Last = Last.Returned } : a)
			.Fault("a failed start can start again", (b, a) => b.State == OrchestratorState.Failed && a.Last == Last.InvalidOperation,
				(b, a) => a with { State = OrchestratorState.Starting, Last = Last.Returned })
			.Fault("a disposed orchestrator completes", (b, a) => b.Disposed && a.Last == Last.ObjectDisposed,
				(b, a) => b.State == OrchestratorState.Started ? a with { State = OrchestratorState.Completing, Last = Last.Returned } : a)
			.Fault("a started orchestrator starts again", (b, a) => b.State == OrchestratorState.Started && a.Last == Last.InvalidOperation,
				(b, a) => a with { State = OrchestratorState.Starting, Last = Last.Returned })
			.Fault("a completion begins before the start", (b, a) => b.State == OrchestratorState.NotStarted && a.Last == Last.InvalidOperation,
				(b, a) => a with { State = OrchestratorState.Completing, Last = Last.Returned })
			.Fault("an interrupted orchestrator accepts writes", (b, a) => b.State == OrchestratorState.Interrupted && a.Last == Last.InvalidOperation,
				(b, a) => b.State == OrchestratorState.Interrupted ? a with { Last = Last.Returned } : a)
			.Fault("dispose is undone", (b, a) => b.Disposed && a.Last == Last.Returned && a.Disposed,
				(b, a) => a with { Disposed = false });
		var report = spec.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a completion succeeded twice").Should().Be("COMPLETED-IS-FINAL");
		report.CaughtBy("a failed start can start again").Should().Be("FAILED-IS-FINAL");
		report.CaughtBy("a disposed orchestrator completes").Should().Be("DISPOSED-NEVER-COMPLETES");
		report.CaughtBy("a started orchestrator starts again").Should().Be("START-ONCE");
		report.CaughtBy("a completion begins before the start").Should().Be("COMPLETE-FROM-STARTED");
		report.CaughtBy("an interrupted orchestrator accepts writes").Should().Be("NO-WRITE-AFTER-COMMIT");
		report.CaughtBy("dispose is undone").Should().Be("DISPOSE-IS-NOT-UNDONE");
	}
}
