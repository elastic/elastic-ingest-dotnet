// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Enrichment;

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

	/// <summary>
	/// Creates what AI enrichment needs in Elasticsearch (the lookup index, the enrich policy and its pipeline), so it exists before the
	/// channels are bootstrapped. A pre-bootstrap step. The caller keeps the <paramref name="enrichment"/> and disposes it.
	/// </summary>
	/// <param name="enrichment">The enrichment orchestrator of the secondary index</param>
	public static IIngestStep AiEnrichmentInitialize(AiEnrichmentOrchestrator enrichment) =>
		new AiEnrichmentInitializeStep(enrichment ?? throw new ArgumentNullException(nameof(enrichment)));

	/// <summary>
	/// Enriches the documents of the secondary index that need it, through the read alias of the secondary, which the built-in completion has
	/// just moved to the index of this run. A complete step, so it runs after the aliases swapped. Documents that fail are reported through
	/// <paramref name="onProgress"/> and left for the next run: they do not fail the workflow.
	/// The caller keeps the <paramref name="enrichment"/> and disposes it.
	/// </summary>
	/// <param name="enrichment">The enrichment orchestrator of the secondary index</param>
	/// <param name="options">How much to enrich, and for how long</param>
	/// <param name="onProgress">Called with every progress report of the enrichment</param>
	public static IIngestStep AiEnrich(
		AiEnrichmentOrchestrator enrichment,
		AiEnrichmentOptions? options = null,
		Action<AiEnrichmentProgress>? onProgress = null
	) => new AiEnrichStep(enrichment ?? throw new ArgumentNullException(nameof(enrichment)), options, onProgress);

	private sealed class AiEnrichmentInitializeStep(AiEnrichmentOrchestrator enrichment) : IIngestStep
	{
		public string Name => "AiEnrichmentInitialize";

		public IReadOnlyCollection<ContextKey> Requires { get; } = [];

		public IReadOnlyCollection<ContextKey> Provides { get; } = [];

		public bool MutatesCluster => true;

		public async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
		{
			await enrichment.InitializeAsync(ctx).ConfigureAwait(false);
			return StepOutcome.Succeeded();
		}
	}

	private sealed class AiEnrichStep(AiEnrichmentOrchestrator enrichment, AiEnrichmentOptions? options, Action<AiEnrichmentProgress>? onProgress) : IIngestStep
	{
		public string Name => "AiEnrich";

		public IReadOnlyCollection<ContextKey> Requires { get; } =
		[
			WorkflowKeys.SecondaryReadAlias
		];

		public IReadOnlyCollection<ContextKey> Provides { get; } = [];

		public bool MutatesCluster => true;

		public async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
		{
			var target = context.Get(WorkflowKeys.SecondaryReadAlias);
			await foreach (var progress in enrichment.EnrichAsync(target, options, ctx).ConfigureAwait(false))
				onProgress?.Invoke(progress);
			return StepOutcome.Succeeded();
		}
	}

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
