// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// The ready-made workflows that keep a primary and a secondary index in step, by name. Each returns the run: start it, write to it, and
/// complete it. A run is used once, a new run needs a new workflow. The settings are set in a callback on an options interface.
/// </summary>
public static class IngestWorkflows
{
	/// <summary>
	/// Every run sends the whole data set: what a run did not send is removed from both indices when it completes.
	/// </summary>
	/// <param name="transport">The transport to Elasticsearch</param>
	/// <param name="primary">The context of the primary index, where the documents are written to</param>
	/// <param name="secondary">The context of the secondary index, which follows the primary</param>
	/// <param name="configure">Sets the options of the workflow</param>
	public static IIngestRun<TEvent> IncrementalSync<TEvent>(
		ITransport transport,
		ElasticsearchTypeContext primary,
		ElasticsearchTypeContext secondary,
		Action<IIncrementalSyncOptions<TEvent>>? configure = null
	) where TEvent : class
	{
		var o = Options<IncrementalSyncOptions<TEvent>, IIncrementalSyncOptions<TEvent>>(new(), configure);
		return Finish(
			new IncrementalSyncOrchestrator<TEvent>(transport, primary, secondary)
			{
				ForceReindex = o.ForceReindex,
				OnDeleteByQueryProgress = o.OnDeleteByQueryProgress,
				OnPostComplete = o.OnPostComplete,
				LastUpdatedField = o.LastUpdatedField ?? primary.LastUpdatedFieldName ?? "last_updated",
				BatchIndexDateField = o.BatchIndexDateField ?? primary.BatchIndexDateFieldName ?? "batch_index_date",
				Provenance = o.Provenance,
				FixedBatchTimestamp = o.BatchTimestamp ?? DateTimeOffset.UtcNow,
				PrepareSteps = o.PrepareSteps.ToArray(),
				CompleteSteps = o.CompleteSteps.ToArray(),
				ConfigurePrimary = o.ConfigurePrimary,
				ConfigureSecondary = o.ConfigureSecondary,
				OnReindexProgress = o.OnReindexProgress,
				OnRolloverDecision = o.OnRolloverDecision
			},
			o,
			false
		);
	}

	/// <summary>
	/// Every run sends the documents that changed: nothing is removed when it completes. A run that rolled an index over backfills it first,
	/// through <see cref="IRolloverBackfills.BackfillRolledOverIndicesAsync"/>.
	/// </summary>
	/// <param name="transport">The transport to Elasticsearch</param>
	/// <param name="primary">The context of the primary index, where the documents are written to</param>
	/// <param name="secondary">The context of the secondary index, which follows the primary</param>
	/// <param name="configure">Sets the options of the workflow</param>
	public static IDeltaIngestRun<TEvent> DeltaSync<TEvent>(
		ITransport transport,
		ElasticsearchTypeContext primary,
		ElasticsearchTypeContext secondary,
		Action<IDeltaSyncOptions<TEvent>>? configure = null
	) where TEvent : class
	{
		var o = Options<DeltaSyncOptions<TEvent>, IDeltaSyncOptions<TEvent>>(new(), configure);
		return Finish(
			new DeltaSyncOrchestrator<TEvent>(transport, primary, secondary)
			{
				OnPostComplete = o.OnPostComplete,
				LastUpdatedField = o.LastUpdatedField ?? primary.LastUpdatedFieldName ?? "last_updated",
				BatchIndexDateField = o.BatchIndexDateField ?? primary.BatchIndexDateFieldName ?? "batch_index_date",
				Provenance = o.Provenance,
				FixedBatchTimestamp = o.BatchTimestamp ?? DateTimeOffset.UtcNow,
				PrepareSteps = o.PrepareSteps.ToArray(),
				CompleteSteps = o.CompleteSteps.ToArray(),
				ConfigurePrimary = o.ConfigurePrimary,
				ConfigureSecondary = o.ConfigureSecondary,
				OnReindexProgress = o.OnReindexProgress,
				OnRolloverDecision = o.OnRolloverDecision
			},
			o,
			true
		);
	}

	/// <inheritdoc cref="IncrementalSync{TEvent}(ITransport, ElasticsearchTypeContext, ElasticsearchTypeContext, Action{IIncrementalSyncOptions{TEvent}})"/>
	public static IIngestRun<TEvent> IncrementalSync<TEvent>(
		ITransport transport,
		IStaticMappingResolver<TEvent> primary,
		IStaticMappingResolver<TEvent> secondary,
		Action<IIncrementalSyncOptions<TEvent>>? configure = null
	) where TEvent : class
	{
		var o = Options<IncrementalSyncOptions<TEvent>, IIncrementalSyncOptions<TEvent>>(new(), configure);
		return Finish(
			new IncrementalSyncOrchestrator<TEvent>(transport, primary, secondary)
			{
				ForceReindex = o.ForceReindex,
				OnDeleteByQueryProgress = o.OnDeleteByQueryProgress,
				OnPostComplete = o.OnPostComplete,
				LastUpdatedField = o.LastUpdatedField ?? primary.LastUpdatedFieldName ?? "last_updated",
				BatchIndexDateField = o.BatchIndexDateField ?? primary.BatchIndexDateFieldName ?? "batch_index_date",
				Provenance = o.Provenance,
				FixedBatchTimestamp = o.BatchTimestamp ?? DateTimeOffset.UtcNow,
				PrepareSteps = o.PrepareSteps.ToArray(),
				CompleteSteps = o.CompleteSteps.ToArray(),
				ConfigurePrimary = o.ConfigurePrimary,
				ConfigureSecondary = o.ConfigureSecondary,
				OnReindexProgress = o.OnReindexProgress,
				OnRolloverDecision = o.OnRolloverDecision
			},
			o,
			false
		);
	}

	/// <inheritdoc cref="DeltaSync{TEvent}(ITransport, ElasticsearchTypeContext, ElasticsearchTypeContext, Action{IDeltaSyncOptions{TEvent}})"/>
	public static IDeltaIngestRun<TEvent> DeltaSync<TEvent>(
		ITransport transport,
		IStaticMappingResolver<TEvent> primary,
		IStaticMappingResolver<TEvent> secondary,
		Action<IDeltaSyncOptions<TEvent>>? configure = null
	) where TEvent : class
	{
		var o = Options<DeltaSyncOptions<TEvent>, IDeltaSyncOptions<TEvent>>(new(), configure);
		return Finish(
			new DeltaSyncOrchestrator<TEvent>(transport, primary, secondary)
			{
				OnPostComplete = o.OnPostComplete,
				LastUpdatedField = o.LastUpdatedField ?? primary.LastUpdatedFieldName ?? "last_updated",
				BatchIndexDateField = o.BatchIndexDateField ?? primary.BatchIndexDateFieldName ?? "batch_index_date",
				Provenance = o.Provenance,
				FixedBatchTimestamp = o.BatchTimestamp ?? DateTimeOffset.UtcNow,
				PrepareSteps = o.PrepareSteps.ToArray(),
				CompleteSteps = o.CompleteSteps.ToArray(),
				ConfigurePrimary = o.ConfigurePrimary,
				ConfigureSecondary = o.ConfigureSecondary,
				OnReindexProgress = o.OnReindexProgress,
				OnRolloverDecision = o.OnRolloverDecision
			},
			o,
			true
		);
	}

	/// <summary>
	/// Checks the plans of the steps the caller added, so a step that needs what nothing provides is found when the workflow is built and not
	/// in the middle of a run, and registers the steps that run before the bootstrap.
	/// </summary>
	private static TRun Finish<TRun, TEvent>(TRun run, ISyncOptions<TEvent> options, bool delta) where TRun : IIngestRun<TEvent> where TEvent : class
	{
		foreach (var step in options.PreBootstrapSteps)
			_ = run.AddPreBootstrapTask(WorkflowSteps.AsPreBootstrapTask(step));
		_ = WorkflowSteps.Plan(WorkflowSteps.Available(delta), options.PrepareSteps);
		_ = WorkflowSteps.Plan(WorkflowSteps.Available(delta), options.CompleteSteps);
		return run;
	}

	private static TImpl Options<TImpl, TInterface>(TImpl options, Action<TInterface>? configure) where TImpl : TInterface
	{
		configure?.Invoke(options);
		return options;
	}
}
