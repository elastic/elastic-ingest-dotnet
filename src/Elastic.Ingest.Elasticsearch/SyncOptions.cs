// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>What the two sync workflows have in common. Set it in the callback of <see cref="IngestWorkflows"/>.</summary>
public interface ISyncOptions<TEvent> where TEvent : class
{
	/// <summary>
	/// The field name used for last-updated range queries in the reindex-updates step. When it is not set the name comes from the primary
	/// context (<c>[LastUpdated]</c>), and without one it is <c>last_updated</c>.
	/// </summary>
	string? LastUpdatedField { get; set; }

	/// <summary>
	/// The field name stamped on each document for observability and the reindex-updates cutoff. When it is not set the name comes from the
	/// primary context (<c>[BatchIndexDate]</c>), and without one it is <c>batch_index_date</c>.
	/// </summary>
	string? BatchIndexDateField { get; set; }

	/// <summary>
	/// The mechanism that writes the documents, such as a workflow or a job. For every document that derives from
	/// <see cref="AiIndexDocument"/> the workflow calls <see cref="AiIndexDocument.StampProvenance"/> with it, at the batch timestamp.
	/// <c>created_by</c> is only set when it is empty, so a caller that reads the stored document can carry the original creator over.
	/// </summary>
	AiIndexActor? Provenance { get; set; }

	/// <summary>
	/// Pins the batch timestamp of the run, which is stamped on every document and names the index a rollover creates (to the second). Unset it is the
	/// time the workflow was created. Pin it to make a run deterministic in a test, or to keep two runs that start in the same second apart.
	/// </summary>
	DateTimeOffset? BatchTimestamp { get; set; }

	/// <summary>Steps that run before the channels are bootstrapped, with nothing resolved yet (see <see cref="IngestSteps"/>).</summary>
	IList<IIngestStep> PreBootstrapSteps { get; }

	/// <summary>Steps that run when the start finished, before it returns: they can read <see cref="WorkflowKeys"/>.</summary>
	IList<IIngestStep> PrepareSteps { get; }

	/// <summary>
	/// Steps that run after the built-in completion, in order, and that can read <see cref="WorkflowKeys"/>. A step that changes the cluster
	/// and finished is not run again when the completion is resumed.
	/// </summary>
	IList<IIngestStep> CompleteSteps { get; }

	/// <summary>Optional configuration callback for the primary channel options.</summary>
	Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; set; }

	/// <summary>Optional configuration callback for the secondary channel options.</summary>
	Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; set; }

	/// <summary>
	/// Callback invoked on each progress poll during a server-side _reindex step. The string is a label identifying the step
	/// (for example <c>reindex-updates</c>).
	/// </summary>
	Action<string, ReindexProgress>? OnReindexProgress { get; set; }

	/// <summary>
	/// Callback invoked when a rollover decision is made for an index during <see cref="IIngestRun{TEvent}.StartAsync"/>: once for the
	/// primary and once for the secondary index.
	/// </summary>
	Action<IndexRolloverInfo>? OnRolloverDecision { get; set; }
}

/// <summary>The settings of <see cref="IngestWorkflows.IncrementalSync{TEvent}(ITransport, Elastic.Mapping.ElasticsearchTypeContext, Elastic.Mapping.ElasticsearchTypeContext, Action{IIncrementalSyncOptions{TEvent}})"/>.</summary>
public interface IIncrementalSyncOptions<TEvent> : ISyncOptions<TEvent> where TEvent : class
{
	/// <summary>
	/// Replace every incoming document even when its content hash matches the stored one. The stored hash stays deterministic, so the next run
	/// without this flag matches again and skips unchanged documents.
	/// </summary>
	bool ForceReindex { get; set; }

	/// <summary>Callback invoked on each progress poll during a _delete_by_query step. The string is a label identifying the step.</summary>
	Action<string, DeleteByQueryProgress>? OnDeleteByQueryProgress { get; set; }

	/// <summary>Optional hook that runs after the completion finished all its operations.</summary>
	Func<OrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; set; }
}

/// <summary>The settings of <see cref="IngestWorkflows.DeltaSync{TEvent}(ITransport, Elastic.Mapping.ElasticsearchTypeContext, Elastic.Mapping.ElasticsearchTypeContext, Action{IDeltaSyncOptions{TEvent}})"/>.</summary>
public interface IDeltaSyncOptions<TEvent> : ISyncOptions<TEvent> where TEvent : class
{
	/// <summary>Optional hook that runs after the completion finished all its operations.</summary>
	Func<DeltaOrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; set; }
}

internal sealed class IncrementalSyncOptions<TEvent> : IIncrementalSyncOptions<TEvent> where TEvent : class
{
	public string? LastUpdatedField { get; set; }
	public string? BatchIndexDateField { get; set; }
	public AiIndexActor? Provenance { get; set; }
	public DateTimeOffset? BatchTimestamp { get; set; }
	public IList<IIngestStep> PreBootstrapSteps { get; } = [];
	public IList<IIngestStep> PrepareSteps { get; } = [];
	public IList<IIngestStep> CompleteSteps { get; } = [];
	public Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; set; }
	public Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; set; }
	public Action<string, ReindexProgress>? OnReindexProgress { get; set; }
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; set; }
	public bool ForceReindex { get; set; }
	public Action<string, DeleteByQueryProgress>? OnDeleteByQueryProgress { get; set; }
	public Func<OrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; set; }
}

internal sealed class DeltaSyncOptions<TEvent> : IDeltaSyncOptions<TEvent> where TEvent : class
{
	public string? LastUpdatedField { get; set; }
	public string? BatchIndexDateField { get; set; }
	public AiIndexActor? Provenance { get; set; }
	public DateTimeOffset? BatchTimestamp { get; set; }
	public IList<IIngestStep> PreBootstrapSteps { get; } = [];
	public IList<IIngestStep> PrepareSteps { get; } = [];
	public IList<IIngestStep> CompleteSteps { get; } = [];
	public Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; set; }
	public Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; set; }
	public Action<string, ReindexProgress>? OnReindexProgress { get; set; }
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; set; }
	public Func<DeltaOrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; set; }
}

/// <summary>
/// The delta sync workflow. Next to what every run does it backfills an index that rolled over, which has to finish before the first
/// document is written (<see cref="IRolloverBackfills"/>, or <see cref="IngestSteps.BackfillRolledOver"/> as a prepare step).
/// </summary>
public interface IDeltaIngestRun<TEvent> : IIngestRun<TEvent>, IRolloverBackfills where TEvent : class;
