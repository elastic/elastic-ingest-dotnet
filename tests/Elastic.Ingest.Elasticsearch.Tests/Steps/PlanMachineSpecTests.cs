// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Steps;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Steps;

/// <summary>
/// The run of a plan of three steps as a specification: a pure transition system, the requirements it must meet, a proof that they hold on
/// every reachable state, and a check that <see cref="PlanMachine"/> takes every transition of the model and agrees on each.
/// </summary>
public class PlanMachineSpecTests
{
	private const int Total = 3;

	private enum Last : byte { Returned, InvalidOperation }

	private readonly record struct S(PlanPhase Phase, int Index, Last Last)
	{
		public S Step(PlanPhase phase, int index) => new(phase, index, Last.Returned);
		public S Refused() => this with { Last = Last.InvalidOperation };

		public S Begin() => Phase == PlanPhase.Ready ? Step(Total == 0 ? PlanPhase.Completed : PlanPhase.Running, Index) : Refused();

		public S StepEnded() =>
			Phase != PlanPhase.Running ? Refused()
			: Index + 1 == Total ? Step(PlanPhase.Completed, Total)
			: Step(PlanPhase.Running, Index + 1);

		public S StepFailed() => Phase == PlanPhase.Running ? Step(PlanPhase.Failed, Index) : Refused();

		public S Cancel() => Phase is PlanPhase.Ready or PlanPhase.Running ? Step(PlanPhase.Cancelled, Index) : this with { Last = Last.Returned };
	}

	private static Spec<S> Model() =>
		Spec.From(new S(PlanPhase.Ready, 0, Last.Returned))
			.Action("Begin", s => s.Begin())
			.Action("StepEnded", s => s.StepEnded())
			.Action("StepFailed", s => s.StepFailed())
			.Action("Cancel", s => s.Cancel())
			.Never("COMPLETED-IS-FINAL", "A plan that completed stays completed.",
				(b, a) => b.Phase == PlanPhase.Completed && a.Phase != PlanPhase.Completed)
			.Never("STOPS-AT-FIRST-FAILURE", "After a failure no step runs: the plan stays failed at the step that failed.",
				(b, a) => b.Phase == PlanPhase.Failed && (a.Phase != PlanPhase.Failed || a.Index != b.Index))
			.Never("CANCEL-IS-TERMINAL", "A cancelled plan stays cancelled.",
				(b, a) => b.Phase == PlanPhase.Cancelled && a.Phase != PlanPhase.Cancelled)
			.Never("NO-STEP-RUNS-TWICE", "The step that runs only moves forward, by one at a time.",
				(b, a) => a.Index < b.Index || a.Index > b.Index + 1)
			.Never("RUNS-ONCE", "A plan that ended does not run again.",
				(b, a) => b.Phase is PlanPhase.Completed or PlanPhase.Failed or PlanPhase.Cancelled && a.Phase == PlanPhase.Running)
			.Rule("A-FAILED-STEP-FAILS-THE-PLAN", "A step that fails fails the plan at once.", "StepFailed", (b, a) => a.Last == Last.InvalidOperation || a.Phase == PlanPhase.Failed)
			.Rule("THE-LAST-STEP-COMPLETES-THE-PLAN", "The step after the last one is the end of the plan.", "StepEnded",
				(b, a) => a.Last == Last.InvalidOperation || b.Index + 1 != Total || a.Phase == PlanPhase.Completed)
			.Reachable("CAN-COMPLETE", "A plan can complete.", s => s.Phase == PlanPhase.Completed && s.Index == Total)
			.Reachable("CAN-FAIL-AT-THE-LAST-STEP", "A plan can fail at its last step.", s => s.Phase == PlanPhase.Failed && s.Index == Total - 1)
			.Reachable("CAN-CANCEL-MIDWAY", "A plan can be cancelled while it runs.", s => s.Phase == PlanPhase.Cancelled && s.Index == 1)
			.Reachable("CAN-CANCEL-BEFORE-IT-RUNS", "A plan can be cancelled before it runs.", s => s.Phase == PlanPhase.Cancelled && s.Index == 0)
			.Print(s => $"{s.Phase}@{s.Index}/{s.Last}");

	private static bool Apply(PlanMachine m, Transition<S> t)
	{
		var thrown = Last.Returned;
		try
		{
			switch (t.Action)
			{
				case "Begin": m.Begin(); break;
				case "StepEnded": m.StepEnded(); break;
				case "StepFailed": m.StepFailed(); break;
				case "Cancel": m.Cancel(); break;
				default: throw new InvalidOperationException(t.Action);
			}
		}
		catch (InvalidOperationException)
		{
			thrown = Last.InvalidOperation;
		}
		return m.Phase == t.After.Phase && m.Index == t.After.Index && thrown == t.After.Last;
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/state-machines.md", "step-plan", Model().Mermaid(200));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().BeGreaterThan(8);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheImplementationTakesEveryTransitionOfTheModel()
	{
		var report = Model().ConformExhaustive(() => new PlanMachine(Total), Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var spec = Model()
			.Fault("a step runs after a failure", (b, a) => b.Phase == PlanPhase.Failed && a.Last == Last.InvalidOperation,
				(b, a) => a with { Phase = PlanPhase.Running, Index = b.Index + 1, Last = Last.Returned })
			.Fault("a completed plan runs again", (b, a) => b.Phase == PlanPhase.Completed && a.Last == Last.InvalidOperation,
				(b, a) => a with { Phase = PlanPhase.Running, Index = 0, Last = Last.Returned })
			.Fault("a cancelled plan is revived", (b, a) => b.Phase == PlanPhase.Cancelled && a.Last == Last.InvalidOperation,
				(b, a) => a with { Phase = PlanPhase.Running, Last = Last.Returned })
			.Fault("a step runs twice", (b, a) => a.Phase == PlanPhase.Running && b.Phase == PlanPhase.Running && a.Index == b.Index + 1,
				(b, a) => a with { Index = b.Index })
			.Fault("a failure does not stop the plan", (b, a) => a.Phase == PlanPhase.Failed && b.Phase == PlanPhase.Running,
				(b, a) => a with { Phase = PlanPhase.Running, Index = b.Index + 1 < Total ? b.Index + 1 : b.Index });
		var report = spec.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a step runs after a failure").Should().Be("STOPS-AT-FIRST-FAILURE");
		report.CaughtBy("a completed plan runs again").Should().Be("COMPLETED-IS-FINAL");
		report.CaughtBy("a cancelled plan is revived").Should().Be("CANCEL-IS-TERMINAL");
	}
}
