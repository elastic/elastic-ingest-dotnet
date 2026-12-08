// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// Steps to add to a sync workflow through the options of <see cref="IngestWorkflows"/>: <c>PreBootstrapSteps</c> run before the channels are
/// bootstrapped, <c>PrepareSteps</c> after the start, <c>CompleteSteps</c> after the built-in completion.
/// </summary>
public static class IngestSteps
{
	/// <summary>
	/// Fills the indices a delta run rolled over from the ones they replace and moves their write alias, which has to finish before the first
	/// document is written. A prepare step of <see cref="IngestWorkflows.DeltaSync{TEvent}(Elastic.Transport.ITransport, Elastic.Mapping.ElasticsearchTypeContext, Elastic.Mapping.ElasticsearchTypeContext, System.Action{IDeltaSyncOptions{TEvent}})"/>.
	/// </summary>
	/// <param name="onProgress">Called on each poll of a backfill</param>
	public static IIngestStep BackfillRolledOver(Action<RolloverBackfillProgress>? onProgress = null) => new BackfillRolledOverStep(onProgress);

	private sealed class BackfillRolledOverStep(Action<RolloverBackfillProgress>? onProgress) : IIngestStep
	{
		public string Name => "BackfillRolledOver";

		public IReadOnlyCollection<ContextKey> Requires { get; } =
		[
			WorkflowKeys.RolloverBackfills
		];

		public IReadOnlyCollection<ContextKey> Provides { get; } = [];

		public bool MutatesCluster => true;

		public async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
		{
			var backfills = context.Get(WorkflowKeys.RolloverBackfills);
			var any = false;
			await foreach (var progress in backfills.BackfillRolledOverIndicesAsync(ctx).ConfigureAwait(false))
			{
				any = true;
				onProgress?.Invoke(progress);
			}
			return any ? StepOutcome.Succeeded() : StepOutcome.Skipped("no index rolled over");
		}
	}
}
