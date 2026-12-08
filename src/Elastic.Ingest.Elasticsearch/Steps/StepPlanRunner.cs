// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>How a step ended in a run, and what it said.</summary>
/// <param name="Step">The name of the step.</param>
/// <param name="Outcome">What the step reported, or what the runner made of what it did.</param>
internal readonly record struct StepRun(string Step, StepOutcome Outcome);

/// <summary>What a run of a <see cref="StepPlan"/> did.</summary>
/// <param name="Completed">Whether every step ran and none failed.</param>
/// <param name="Steps">The steps that ran, in order. The last one is the one that failed when the run did not complete.</param>
internal sealed record PlanResult(bool Completed, IReadOnlyList<StepRun> Steps)
{
	/// <summary>The step that failed, when one did.</summary>
	public StepRun? Failure => Completed ? null : Steps.Count > 0 ? Steps[Steps.Count - 1] : null;
}

/// <summary>
/// Runs the steps of a <see cref="StepPlan"/> in order and stops at the first one that fails. With <see cref="BootstrapMethod.Failure"/> that
/// failure is thrown once; with <see cref="BootstrapMethod.Silent"/> nothing is thrown and the result says what failed. A step is not trusted
/// with its own contract: one that succeeds without providing a key it declared, provides one while skipping, or needs a key that is not set
/// has failed.
/// </summary>
internal static class StepPlanRunner
{
	/// <summary>Runs the plan.</summary>
	/// <param name="plan">The plan.</param>
	/// <param name="context">What the steps share, which also says how a failure is reported.</param>
	/// <param name="ctx">Cancels the run. A cancelled run throws <see cref="OperationCanceledException"/>, whatever the method.</param>
	public static async Task<PlanResult> RunAsync(StepPlan plan, IngestContext context, CancellationToken ctx = default)
	{
		_ = plan ?? throw new ArgumentNullException(nameof(plan));
		_ = context ?? throw new ArgumentNullException(nameof(context));

		var machine = new PlanMachine(plan.Steps.Count);
		var runs = new List<StepRun>(plan.Steps.Count);
		machine.Begin();

		while (machine.Phase == PlanPhase.Running)
		{
			var step = plan.Steps[machine.Index];
			StepOutcome outcome;
			try
			{
				ctx.ThrowIfCancellationRequested();
				outcome = await RunStepAsync(step, context, ctx).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (ctx.IsCancellationRequested)
			{
				machine.Cancel();
				throw;
			}
			catch (Exception e) when (context.BootstrapMethod == BootstrapMethod.Silent)
			{
				outcome = StepOutcome.Failed($"The step '{step.Name}' threw: {e.Message}", e);
			}

			runs.Add(new StepRun(step.Name, outcome));
			if (outcome.Result == StepResult.Failed)
				machine.StepFailed();
			else
				machine.StepEnded();
		}

		var result = new PlanResult(machine.Phase == PlanPhase.Completed, runs);
		if (!result.Completed && context.BootstrapMethod != BootstrapMethod.Silent)
			throw result.Failure!.Value.Outcome.Error ?? new InvalidOperationException(result.Failure.Value.Outcome.Message);
		return result;
	}

	private static async Task<StepOutcome> RunStepAsync(IIngestStep step, IngestContext context, CancellationToken ctx)
	{
		foreach (var key in step.Requires.Where(k => !context.Has(k)))
			return StepOutcome.Failed($"The step '{step.Name}' requires '{key.Name}', which is not set.");

		var before = new HashSet<ContextKey>(step.Provides.Where(context.Has));
		var outcome = await step.RunAsync(context, ctx).ConfigureAwait(false);

		switch (outcome.Result)
		{
			case StepResult.Succeeded:
				foreach (var key in step.Provides.Where(k => !context.Has(k)))
					return StepOutcome.Failed($"The step '{step.Name}' succeeded without providing '{key.Name}'.");
				break;
			case StepResult.Skipped:
				foreach (var key in step.Provides.Where(k => context.Has(k) && !before.Contains(k)))
					return StepOutcome.Failed($"The step '{step.Name}' skipped but provided '{key.Name}'.");
				break;
		}
		return outcome;
	}
}
