// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Tests;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// What a caller can observe of a channel's life, as a specification: running, completing once TryComplete closed it while items still wait,
/// drained once every accepted item ended, disposed. The spec is proved on its whole state space, and the real channel is driven along every
/// transition of that proof and must answer as the model does. A call that is only in flight (items still being exported) has no observable
/// state of its own, so the model does not dispose a channel that is completing: the answer of that dispose depends on a race.
/// </summary>
[NotInParallel]
public class ChannelPhaseSpecTests
{
	private enum Phase : byte { Running, Completing, Drained, Disposed }

	/// <summary>What the last call answered, when it answered a bool.</summary>
	private enum Answer : byte { None, True, False }

	private readonly record struct S(Phase Phase, bool Items, bool WasDrained, Answer Last)
	{
		public S Answered(bool answer) => this with { Last = answer ? Answer.True : Answer.False };
	}

	private static Spec<S> Model() =>
		Spec.From(new S(Phase.Running, false, false, Answer.None))
			.Action("Write", s => s.Phase == Phase.Running ? (s with { Items = true }).Answered(true) : s.Answered(false))
			.Action("Complete", s => s.Phase == Phase.Running ? (s with { Phase = s.Items ? Phase.Completing : Phase.Drained }).Answered(true) : s.Answered(false))
			// WaitForDrainAsync completes the channel and waits for the last accepted item; answered false only when the channel was disposed before it drained
			.Action("Drain", s => s.Phase == Phase.Disposed ? s.Answered(s.WasDrained) : (s with { Phase = Phase.Drained }).Answered(true))
			.Action("Dispose", s => s.Phase != Phase.Completing, s => s with { Phase = Phase.Disposed, WasDrained = s.Phase == Phase.Drained || s.WasDrained, Last = Answer.None })
			.Never("DRAINED-IS-FINAL", "A drained channel never runs again.", (b, a) => b.Phase == Phase.Drained && a.Phase is Phase.Running or Phase.Completing)
			.Never("DISPOSED-IS-FINAL", "A disposed channel stays disposed.", (b, a) => b.Phase == Phase.Disposed && a.Phase != Phase.Disposed)
			.Never("NO-WRITE-AFTER-COMPLETE", "Once the channel is completed or disposed no item is accepted.", "Write", (b, a) => b.Phase != Phase.Running && a.Last == Answer.True)
			.Never("WRITE-REFUSED-ONLY-WHEN-CLOSED", "A running channel accepts what is written.", "Write", (b, a) => b.Phase == Phase.Running && a.Last == Answer.False)
			.Never("COMPLETE-ONCE", "TryComplete answers true once.", "Complete", (b, a) => b.Phase != Phase.Running && a.Last == Answer.True)
			.Never("DRAIN-ANSWERS-TRUE", "A drain that was not cut short by dispose answers true.", "Drain", (b, a) => b.Phase != Phase.Disposed && a.Last != Answer.True)
			.Never("DRAIN-AFTER-DISPOSE-TELLS-THE-TRUTH", "A channel disposed before it drained answers false, one disposed after answers true.", "Drain",
				(b, a) => b.Phase == Phase.Disposed && (a.Last == Answer.True) != b.WasDrained)
			.Rule("DRAIN-DRAINS", "After a drain that answered true the channel is drained.", "Drain", (b, a) => a.Last != Answer.True || a.Phase == Phase.Drained || a.Phase == Phase.Disposed)
			.Reachable("CAN-BE-DRAINED", "A channel can be drained.", s => s.Phase == Phase.Drained && s.Items)
			.Reachable("CAN-COMPLETE-EMPTY", "An empty channel drains as soon as it is completed.", s => s.Phase == Phase.Drained && !s.Items)
			.Reachable("CAN-BE-COMPLETING", "A channel with items is completing until they ended.", s => s.Phase == Phase.Completing)
			.Reachable("CAN-BE-DISPOSED-DRAINED", "A drained channel can be disposed.", s => s is { Phase: Phase.Disposed, WasDrained: true })
			.Reachable("CAN-BE-DISPOSED-UNDRAINED", "A channel can be disposed before it drained.", s => s is { Phase: Phase.Disposed, WasDrained: false })
			.Print(s => $"{s.Phase}{(s.Items ? "+items" : "")}{(s.WasDrained ? "/was-drained" : "")}/{s.Last}");

	private static bool Apply(ScriptedChannel channel, Transition<S> t)
	{
		var answer = Answer.None;
		switch (t.Action)
		{
			case "Write": answer = channel.TryWrite(new Item(0)) ? Answer.True : Answer.False; break;
			case "Complete": answer = channel.TryComplete() ? Answer.True : Answer.False; break;
			case "Drain": answer = channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().GetAwaiter().GetResult() ? Answer.True : Answer.False; break;
			case "Dispose": channel.Dispose(); break;
			default: throw new InvalidOperationException(t.Action);
		}
		return answer == t.After.Last;
	}

	private static ScriptedChannel Create() => new(ScriptedChannel.Opts(inbound: 10, outbound: 5, concurrency: 1, lifetime: TimeSpan.FromHours(1)));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().BeGreaterThan(8);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheChannelAnswersAsTheModelDoesOnEveryTransition()
	{
		var report = Model().ConformExhaustive(Create, Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var report = Model()
			.Fault("a write is accepted after the channel completed", "Write", (b, a) => b.Phase != Phase.Running ? a with { Last = Answer.True } : a)
			.Fault("a channel completes twice", "Complete", (b, a) => b.Phase != Phase.Running ? a with { Last = Answer.True } : a)
			.Fault("a disposed channel claims it drained", "Drain", (b, a) => b.Phase == Phase.Disposed ? a with { Last = Answer.True } : a)
			.Fault("a drained channel runs again", "Complete", (b, a) => b.Phase == Phase.Drained ? a with { Phase = Phase.Running } : a)
			.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
		report.CaughtBy("a write is accepted after the channel completed").Should().Be("NO-WRITE-AFTER-COMPLETE");
		report.CaughtBy("a disposed channel claims it drained").Should().Be("DRAIN-AFTER-DISPOSE-TELLS-THE-TRUTH");
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/channel-lifecycle.md", "channel-phase", Model().Mermaid(200));
}
