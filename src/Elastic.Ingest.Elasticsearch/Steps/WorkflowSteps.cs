// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>Runs the steps a caller added to a sync workflow, in plans that are checked against what the workflow provides.</summary>
internal static class WorkflowSteps
{
	private static readonly ContextKey[] Common =
	[
		WorkflowKeys.Strategy,
		WorkflowKeys.BatchTimestamp,
		WorkflowKeys.PrimaryWriteAlias,
		WorkflowKeys.SecondaryWriteAlias,
		WorkflowKeys.PrimaryReadAlias,
		WorkflowKeys.SecondaryReadAlias
	];

	/// <summary>The keys the prepare and complete steps of a workflow can rely on.</summary>
	public static IReadOnlyCollection<ContextKey> Available(bool delta) =>
		delta
			? [
				.. Common,
				WorkflowKeys.RolloverBackfills
			]
			: Common;

	/// <summary>Builds the plan of the steps, which throws <see cref="ArgumentException"/> when a step needs what nothing provides.</summary>
	public static StepPlan Plan(IEnumerable<ContextKey> available, IEnumerable<IIngestStep> steps) => StepPlan.Create(available, steps);

	/// <summary>Runs the steps. A step that fails throws, as the bootstrap of a channel does with the method <c>Failure</c>.</summary>
	/// <param name="steps">The steps, in order</param>
	/// <param name="delta">Whether it is the delta workflow, which also provides the rollover backfills</param>
	/// <param name="transport">The transport the context carries</param>
	/// <param name="time">The clock the context carries</param>
	/// <param name="provide">Sets what the workflow provides in the context</param>
	/// <param name="ctx">Cancels the steps</param>
	/// <param name="journal">When there is one, a step that changes the cluster and finished is not run again when a completion resumes.</param>
	public static async Task RunAsync(
		IReadOnlyList<IIngestStep> steps,
		bool delta,
		ITransport transport,
		TimeProvider time,
		Action<IngestContext> provide,
		CompletionJournal? journal,
		CancellationToken ctx
	)
	{
		if (steps.Count == 0)
			return;
		var plan = Plan(Available(delta), journal == null ? steps : steps.Select(s => (IIngestStep)new JournaledStep(s, journal)));
		var context = new IngestContext(transport, BootstrapMethod.Failure, time);
		provide(context);
		_ = await StepPlanRunner.RunAsync(plan, context, ctx).ConfigureAwait(false);
	}

	/// <summary>Turns a step into a task that runs before the bootstrap, with an empty context.</summary>
	public static Func<ITransport, CancellationToken, Task> AsPreBootstrapTask(IIngestStep step)
	{
		var plan = Plan(
			[],
			[
				step
			]
		);
		return async (transport, ctx) => _ = await StepPlanRunner.RunAsync(plan, new IngestContext(transport), ctx).ConfigureAwait(false);
	}

	/// <summary>A step of a completion: one that changes the cluster and finished is not repeated when the completion is resumed.</summary>
	private sealed class JournaledStep(IIngestStep inner, CompletionJournal journal) : IIngestStep
	{
		public string Name => inner.Name;
		public IReadOnlyCollection<ContextKey> Requires => inner.Requires;
		public IReadOnlyCollection<ContextKey> Provides => inner.Provides;
		public bool MutatesCluster => inner.MutatesCluster;

		public async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
		{
			if (!inner.MutatesCluster)
				return await inner.RunAsync(context, ctx).ConfigureAwait(false);
			if (journal.IsDone(Name))
				return StepOutcome.Skipped("done before the completion was interrupted");
			journal.Mutated = true;
			var outcome = await inner.RunAsync(context, ctx).ConfigureAwait(false);
			if (outcome.Result != StepResult.Failed)
				journal.MarkDone(Name);
			return outcome;
		}
	}
}
