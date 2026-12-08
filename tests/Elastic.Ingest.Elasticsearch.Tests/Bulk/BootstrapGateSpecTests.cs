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
/// The gate in front of the first export of a channel that bootstraps itself, as a specification: what the exports that arrive at it do,
/// what a bootstrap that the caller ran does, the requirements, a proof that they hold on every reachable state, and a check that
/// <see cref="BootstrapGate"/> takes every transition the model has and agrees on each. A bootstrap that ends after the gate opened (the one
/// an export ran while the caller's succeeded) changes nothing.
/// </summary>
public class BootstrapGateSpecTests
{
	/// <summary>What the last call did: nothing to report, or the role the export that arrived was given.</summary>
	private enum Last : byte { Returned, Run, Wait, Proceed }

	private readonly record struct S(BootstrapGateState State, Last Last)
	{
		public S Arrive() => State switch
		{
			BootstrapGateState.NotBootstrapped => new S(BootstrapGateState.Bootstrapping, Last.Run),
			BootstrapGateState.Bootstrapping => this with { Last = Last.Wait },
			_ => this with { Last = Last.Proceed }
		};

		public S To(BootstrapGateState state) => new(state, Last.Returned);
	}

	private static Spec<S> Model() =>
		Spec.From(new S(BootstrapGateState.NotBootstrapped, Last.Returned))
			.Action("Arrive", s => s.Arrive())
			.Action("BootstrapSucceeds", s => s.State != BootstrapGateState.NotBootstrapped, s => s.To(BootstrapGateState.Ready))
			.Action("BootstrapFails", s => s.State != BootstrapGateState.NotBootstrapped,
				s => s.To(s.State == BootstrapGateState.Ready ? BootstrapGateState.Ready : BootstrapGateState.NotBootstrapped))
			.Action("ExplicitSucceeds", s => s.To(BootstrapGateState.Ready))
			.Never("READY-IS-FINAL", "Once the bootstrap succeeded the gate stays open.",
				(b, a) => b.State == BootstrapGateState.Ready && a.State != BootstrapGateState.Ready)
			.Never("ONE-BOOTSTRAP-AT-A-TIME", "An export that arrives while the bootstrap runs waits for it: it never runs a second one.",
				(b, a) => b.State == BootstrapGateState.Bootstrapping && a.Last == Last.Run)
			.Never("NO-EXPORT-BEFORE-READY", "No export goes ahead before the bootstrap succeeded.",
				(b, a) => a.Last == Last.Proceed && b.State != BootstrapGateState.Ready)
			.Rule("RUN-ONLY-WHEN-NOTHING-RUNS", "The bootstrap is run by the first export to arrive, and again by the next one after a failure.",
				"Arrive", (b, a) => a.Last != Last.Run || b.State == BootstrapGateState.NotBootstrapped)
			.Rule("FAILURE-OPENS-A-RETRY", "A bootstrap that failed leaves the gate where the next export runs it again.",
				"BootstrapFails", (b, a) => b.State != BootstrapGateState.Bootstrapping || a.State == BootstrapGateState.NotBootstrapped)
			.Rule("EXPLICIT-SUCCESS-OPENS-THE-GATE", "A bootstrap that the caller ran successfully opens the gate: the exports go ahead without bootstrapping again.",
				"ExplicitSucceeds", (b, a) => a.State == BootstrapGateState.Ready)
			.Reachable("CAN-BE-READY", "The gate can open.", s => s.State == BootstrapGateState.Ready)
			.Reachable("CAN-OPEN-BY-EXPLICIT-SUCCESS", "A bootstrap the caller ran opens the gate before any export arrived.",
				s => s is { State: BootstrapGateState.Ready, Last: Last.Returned })
			.Reachable("CAN-WAIT", "An export can wait for the bootstrap of another.", s => s.Last == Last.Wait)
			.Reachable("CAN-RUN-AGAIN", "An export can run the bootstrap again after a failure.", s => s is { State: BootstrapGateState.Bootstrapping, Last: Last.Run })
			.Print(s => $"{s.State}/{s.Last}");

	private static bool Apply(BootstrapGate gate, Transition<S> t)
	{
		var last = Last.Returned;
		switch (t.Action)
		{
			case "Arrive":
				last = gate.Begin(out _) switch
				{
					BootstrapGateRole.Run => Last.Run,
					BootstrapGateRole.Wait => Last.Wait,
					_ => Last.Proceed
				};
				break;
			case "BootstrapSucceeds": gate.Succeeded(); break;
			case "ExplicitSucceeds": gate.ExplicitlyBootstrapped(); break;
			case "BootstrapFails": gate.Failed(new InvalidOperationException("the bootstrap failed")); break;
			default: throw new InvalidOperationException(t.Action);
		}
		return gate.State == t.After.State && last == t.After.Last;
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/state-machines.md", "bootstrap-gate", Model().Mermaid(200));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().BeGreaterThan(3);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheImplementationTakesEveryTransitionOfTheModel()
	{
		var report = Model().ConformExhaustive(() => new BootstrapGate(), Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var spec = Model()
			.Fault("an export runs a second bootstrap", (b, a) => b.State == BootstrapGateState.Bootstrapping && a.Last == Last.Wait,
				(b, a) => a with { Last = Last.Run })
			.Fault("an export goes ahead while the bootstrap runs", (b, a) => b.State == BootstrapGateState.Bootstrapping && a.Last == Last.Wait,
				(b, a) => a with { Last = Last.Proceed })
			.Fault("the gate closes again", (b, a) => b.State == BootstrapGateState.Ready && a.Last == Last.Proceed,
				(b, a) => a with { State = BootstrapGateState.NotBootstrapped })
			.Fault("a failed bootstrap leaves the gate shut", (b, a) => b.State == BootstrapGateState.Bootstrapping && a.State == BootstrapGateState.NotBootstrapped && a.Last == Last.Returned,
				(b, a) => a with { State = BootstrapGateState.Bootstrapping })
			.Fault("a bootstrap of the caller is forgotten", (b, a) => b.State == BootstrapGateState.NotBootstrapped && a.State == BootstrapGateState.Ready,
				(b, a) => a with { State = BootstrapGateState.NotBootstrapped });
		var report = spec.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("an export runs a second bootstrap").Should().Be("ONE-BOOTSTRAP-AT-A-TIME");
		report.CaughtBy("an export goes ahead while the bootstrap runs").Should().Be("NO-EXPORT-BEFORE-READY");
		report.CaughtBy("the gate closes again").Should().Be("READY-IS-FINAL");
		report.CaughtBy("a failed bootstrap leaves the gate shut").Should().Be("FAILURE-OPENS-A-RETRY");
		report.CaughtBy("a bootstrap of the caller is forgotten").Should().Be("EXPLICIT-SUCCESS-OPENS-THE-GATE");
	}
}
