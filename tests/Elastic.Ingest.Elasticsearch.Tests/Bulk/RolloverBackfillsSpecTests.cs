// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// The backfills of a delta run as a specification: two indices rolled over, each with a <see cref="BackfillPhase"/>, the requirements that
/// hold on every reachable state, and a check that <see cref="RolloverBackfills"/> takes every transition of the model.
/// </summary>
public class RolloverBackfillsSpecTests
{
	private static readonly RolloverBackfillTask Primary = new("primary", "p-old", "p-new");
	private static readonly RolloverBackfillTask Secondary = new("secondary", "s-old", "s-new");

	private readonly record struct S(BackfillPhase Primary, BackfillPhase Secondary)
	{
		public bool AnyBackfilling => Primary == BackfillPhase.Backfilling || Secondary == BackfillPhase.Backfilling;

		/// <summary>Takes the first pending backfill, when none is running.</summary>
		public S Begin() =>
			AnyBackfilling ? this
			: Primary == BackfillPhase.Pending ? this with { Primary = BackfillPhase.Backfilling }
			: Secondary == BackfillPhase.Pending ? this with { Secondary = BackfillPhase.Backfilling }
			: this;

		/// <summary>A restart detects again what did not swap: those are pending, the swapped ones are gone from the cluster's view.</summary>
		public S Restart() => new(
			Primary == BackfillPhase.Swapped ? BackfillPhase.Swapped : BackfillPhase.Pending,
			Secondary == BackfillPhase.Swapped ? BackfillPhase.Swapped : BackfillPhase.Pending);
	}

	private static Spec<S> Model() =>
		Spec.From(new S(BackfillPhase.Pending, BackfillPhase.Pending))
			.Action("Begin", s => s.Begin())
			.Action("SwapPrimary", s => s.Primary == BackfillPhase.Backfilling, s => s with { Primary = BackfillPhase.Swapped })
			.Action("SwapSecondary", s => s.Secondary == BackfillPhase.Backfilling, s => s with { Secondary = BackfillPhase.Swapped })
			.Action("AbandonPrimary", s => s.Primary == BackfillPhase.Backfilling, s => s with { Primary = BackfillPhase.Pending })
			.Action("AbandonSecondary", s => s.Secondary == BackfillPhase.Backfilling, s => s with { Secondary = BackfillPhase.Pending })
			.Action("Restart", s => s.Restart())
			.Never("SWAP-ONLY-AFTER-BACKFILL", "The write alias moves off the old index only after its backfill ran.",
				(b, a) => (b.Primary != BackfillPhase.Backfilling && b.Primary != BackfillPhase.Swapped && a.Primary == BackfillPhase.Swapped)
					|| (b.Secondary != BackfillPhase.Backfilling && b.Secondary != BackfillPhase.Swapped && a.Secondary == BackfillPhase.Swapped))
			.Never("SWAPPED-IS-FINAL", "A swapped backfill is not run again: the alias no longer has the old index.",
				(b, a) => (b.Primary == BackfillPhase.Swapped && a.Primary != BackfillPhase.Swapped)
					|| (b.Secondary == BackfillPhase.Swapped && a.Secondary != BackfillPhase.Swapped))
			.Never("ONE-AT-A-TIME", "Backfills run one at a time.",
				(b, a) => a is { Primary: BackfillPhase.Backfilling, Secondary: BackfillPhase.Backfilling })
			.Never("IN-ORDER", "Backfills run in the order they were detected.",
				(b, a) => a is { Primary: BackfillPhase.Pending, Secondary: BackfillPhase.Backfilling or BackfillPhase.Swapped })
			.Rule("CANCELLED-BACKFILL-STAYS-PENDING", "A backfill that was cancelled or failed is pending again, not swapped.",
				"AbandonPrimary", (b, a) => a.Primary == BackfillPhase.Pending)
			.Rule("CANCELLED-SECONDARY-STAYS-PENDING", "A backfill that was cancelled or failed is pending again, not swapped.",
				"AbandonSecondary", (b, a) => a.Secondary == BackfillPhase.Pending)
			.Rule("RESTART-REDETECTS-PENDING", "A restart finds the backfills that did not swap pending again, and the swapped ones stay swapped.",
				"Restart", (b, a) => a == b.Restart())
			.Reachable("CAN-FINISH", "Every backfill can swap, which is what lets documents in.",
				s => s is { Primary: BackfillPhase.Swapped, Secondary: BackfillPhase.Swapped })
			.Reachable("CAN-BE-CANCELLED-MIDWAY", "A backfill can be running while the other waits.",
				s => s is { Primary: BackfillPhase.Backfilling, Secondary: BackfillPhase.Pending })
			.Print(s => $"{s.Primary}/{s.Secondary}");

	private static bool Apply(RolloverBackfills impl, Transition<S> t)
	{
		switch (t.Action)
		{
			case "Begin": _ = impl.Begin(); break;
			case "SwapPrimary": impl.Swapped(Primary); break;
			case "SwapSecondary": impl.Swapped(Secondary); break;
			case "AbandonPrimary": impl.Abandon(Primary); break;
			case "AbandonSecondary": impl.Abandon(Secondary); break;
			case "Restart": impl.Detected(new[] { Primary, Secondary }.Where(x => impl.PhaseOf(x) != BackfillPhase.Swapped)); break;
			default: throw new InvalidOperationException(t.Action);
		}
		// documents are accepted exactly when nothing is left to backfill
		var blocked = impl.WritesBlocked == !(t.After is { Primary: BackfillPhase.Swapped, Secondary: BackfillPhase.Swapped });
		return impl.PhaseOf(Primary) == t.After.Primary && impl.PhaseOf(Secondary) == t.After.Secondary && blocked;
	}

	private static RolloverBackfills Fresh()
	{
		var b = new RolloverBackfills();
		b.Detected([Primary, Secondary]);
		return b;
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/state-machines.md", "rollover-backfills", Model().Mermaid(200));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().Be(5);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheImplementationTakesEveryTransitionOfTheModel()
	{
		var report = Model().ConformExhaustive(Fresh, Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var spec = Model()
			.Fault("a pending backfill swaps", (b, a) => b.Primary == BackfillPhase.Pending && a == b,
				(b, a) => a with { Primary = BackfillPhase.Swapped })
			.Fault("a swapped backfill runs again", (b, a) => b.Primary == BackfillPhase.Swapped && a == b,
				(b, a) => a with { Primary = BackfillPhase.Pending })
			.Fault("two backfills run at once", (b, a) => b is { Primary: BackfillPhase.Backfilling, Secondary: BackfillPhase.Pending } && a == b,
				(b, a) => a with { Secondary = BackfillPhase.Backfilling })
			.Fault("the secondary goes before the primary", (b, a) => b is { Primary: BackfillPhase.Pending, Secondary: BackfillPhase.Pending } && a == b,
				(b, a) => a with { Secondary = BackfillPhase.Backfilling });
		var report = spec.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a pending backfill swaps").Should().Be("SWAP-ONLY-AFTER-BACKFILL");
		report.CaughtBy("a swapped backfill runs again").Should().Be("SWAPPED-IS-FINAL");
		report.CaughtBy("two backfills run at once").Should().Be("ONE-AT-A-TIME");
		report.CaughtBy("the secondary goes before the primary").Should().Be("IN-ORDER");
	}
}
