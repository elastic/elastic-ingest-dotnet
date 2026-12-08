// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Helpers;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Helpers.ReindexTaskMonitor;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// Which API a server task is polled on, as a specification: the reindex management API first, the task API for good once the first did not
/// answer, and nothing once the task completed.
/// </summary>
public class TaskPollSpecTests
{
	private readonly record struct S(PollState State);

	private static Spec<S> Model() =>
		Spec.From(new S(PollState.ReindexApi))
			.Action("ReindexApiAnswers", s => s.State != PollState.Completed, s => new S(Next(s.State, ApiShape.ReindexApi, false)))
			.Action("TaskApiAnswers", s => s.State != PollState.Completed, s => new S(Next(s.State, ApiShape.TaskApi, false)))
			.Action("ReindexApiAnswersCompleted", s => s.State != PollState.Completed, s => new S(Next(s.State, ApiShape.ReindexApi, true)))
			.Action("TaskApiAnswersCompleted", s => s.State != PollState.Completed, s => new S(Next(s.State, ApiShape.TaskApi, true)))
			.Never("FALLBACK-IS-STICKY", "Once the reindex API did not answer, the task API is asked for the rest of the task.",
				(b, a) => b.State == PollState.TaskApi && a.State == PollState.ReindexApi)
			.Never("COMPLETED-IS-FINAL", "A completed task is not polled again.",
				(b, a) => b.State == PollState.Completed && a.State != PollState.Completed)
			.Rule("COMPLETION-ENDS-POLLING", "A poll that says the task completed ends the polling, whichever API answered.",
				"ReindexApiAnswersCompleted", (b, a) => a.State == PollState.Completed)
			.Rule("COMPLETION-ENDS-POLLING-ON-THE-TASK-API", "A poll that says the task completed ends the polling, whichever API answered.",
				"TaskApiAnswersCompleted", (b, a) => a.State == PollState.Completed)
			.Rule("TASK-API-ANSWER-SWITCHES", "An answer of the task API moves the polling to the task API.",
				"TaskApiAnswers", (b, a) => a.State == PollState.TaskApi)
			.Rule("REINDEX-API-ANSWER-STAYS", "While the reindex API answers it is asked again.",
				"ReindexApiAnswers", (b, a) => a.State == b.State)
			.Reachable("CAN-FALL-BACK", "A task can be polled on the task API.", s => s.State == PollState.TaskApi)
			.Reachable("CAN-COMPLETE", "A task can complete.", s => s.State == PollState.Completed)
			.Print(s => s.State.ToString());

	private static bool Apply(PollState[] impl, Transition<S> t)
	{
		impl[0] = t.Action switch
		{
			"ReindexApiAnswers" => Next(impl[0], ApiShape.ReindexApi, false),
			"TaskApiAnswers" => Next(impl[0], ApiShape.TaskApi, false),
			"ReindexApiAnswersCompleted" => Next(impl[0], ApiShape.ReindexApi, true),
			"TaskApiAnswersCompleted" => Next(impl[0], ApiShape.TaskApi, true),
			_ => throw new InvalidOperationException(t.Action)
		};
		return impl[0] == t.After.State;
	}

	[Test]
	public void TheDocumentedDiagramIsTheSpec() =>
		SpecDoc.Verify("docs/architecture/state-machines.md", "task-poll", Model().Mermaid(50));

	[Test]
	public void TheRequirementsHoldOnEveryReachableState()
	{
		var report = Model().Exhaustive(Console.WriteLine);
		report.Closed.Should().BeTrue();
		report.States.Should().Be(3);
		report.NeverFired.Should().BeEmpty();
	}

	[Test]
	public void TheImplementationTakesEveryTransitionOfTheModel()
	{
		var report = Model().ConformExhaustive(() => new[] { PollState.ReindexApi }, Apply, Console.WriteLine);
		report.ConformedStates.Should().Be(report.States);
		report.ConformedTransitions.Should().Be(report.Transitions);
	}

	[Test]
	public void TheRequirementsCatchTheFaultsOfAnImplementation()
	{
		var spec = Model()
			.Fault("the fallback is forgotten", (b, a) => b.State == PollState.TaskApi && a.State == PollState.TaskApi,
				(b, a) => new S(PollState.ReindexApi))
			.Fault("a completed task polls again", (b, a) => b.State != PollState.Completed && a.State == PollState.Completed,
				(b, a) => new S(PollState.ReindexApi))
			.Fault("a task api answer does not switch", (b, a) => b.State == PollState.ReindexApi && a.State == PollState.TaskApi,
				(b, a) => new S(PollState.ReindexApi));
		var report = spec.Faults(Console.WriteLine);
		report.Uncaught.Should().BeEmpty();
	}
}
