// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;
using Elastic.Channels.Diagnostics;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// Captures the rollover decision for a single index (primary or secondary).
/// </summary>
/// <param name="Label">Identifies the index — <c>"primary"</c> or <c>"secondary"</c>.</param>
/// <param name="LocalHash">The hash computed locally from the current mappings/settings.</param>
/// <param name="RemoteHash">The hash stored in the existing index template's <c>_meta.hash</c>.</param>
/// <param name="RolledOver">Whether a new backing index was created (hashes differed).</param>
public record IndexRolloverInfo(string Label, string LocalHash, string RemoteHash, bool RolledOver);

/// <summary>
/// Context returned by <see cref="IIngestRun{TEvent}.StartAsync"/> and passed
/// to <see cref="IncrementalSyncOrchestrator{TEvent}.OnPostComplete"/> hooks.
/// </summary>
public class OrchestratorContext<TEvent> : IIngestRunContext where TEvent : class
{
	/// <summary> The resolved ingest strategy (Reindex or Multiplex). </summary>
	public IngestSyncStrategy Strategy { get; init; }

	/// <summary> The batch timestamp used for range queries during completion. </summary>
	public DateTimeOffset BatchTimestamp { get; init; }

	/// <summary> The resolved primary write alias (or data stream name). </summary>
	public string PrimaryWriteAlias { get; init; } = null!;

	/// <summary> The resolved secondary write alias (or data stream name). </summary>
	public string SecondaryWriteAlias { get; init; } = null!;

	/// <summary> The resolved primary read target (ReadAlias or fallback to write alias). </summary>
	public string PrimaryReadAlias { get; init; } = null!;

	/// <summary> The resolved secondary read target (ReadAlias or fallback to write alias). </summary>
	public string SecondaryReadAlias { get; init; } = null!;

	/// <summary> Rollover decision details for the primary index. </summary>
	public IndexRolloverInfo? PrimaryRollover { get; init; }

	/// <summary> Rollover decision details for the secondary index. </summary>
	public IndexRolloverInfo? SecondaryRollover { get; init; }
}

/// <summary>
/// Orchestrates two Elasticsearch channels (primary + secondary) sharing the same document type
/// for incremental sync workflows. Uses Reindex (write to primary, reindex changed docs to
/// secondary) when the secondary alias already exists, because the secondary may contain
/// semantic_text fields that reject scripted bulk upserts. When the secondary's template hash
/// has changed, a new backing index is created and all data is reindexed from primary.
/// Multiplex (write to both) is only used when creating entirely new backing indices.
/// </summary>
internal class IncrementalSyncOrchestrator<TEvent> : SyncRun<TEvent> where TEvent : class
{

	private bool _primaryRolledOver;
	private OrchestratorContext<TEvent>? _context;

	/// <summary>
	/// Creates the orchestrator from two <see cref="IStaticMappingResolver{T}"/> instances
	/// (one per index target). Each resolver carries its own <see cref="ElasticsearchTypeContext"/>
	/// with fully configured <see cref="IndexStrategy"/> and <see cref="SearchStrategy"/>.
	/// Batch tracking field names and setter delegates are resolved from the primary resolver.
	/// </summary>
	public IncrementalSyncOrchestrator(ITransport transport, IStaticMappingResolver<TEvent> primary, IStaticMappingResolver<TEvent> secondary) : base(
			transport,
			primary.Context,
			secondary.Context,
			primary.SetBatchIndexDate,
			primary.SetLastUpdated
		)
	{
		BatchIndexDateField = primary.BatchIndexDateFieldName ?? "batch_index_date";
		LastUpdatedField = primary.LastUpdatedFieldName ?? "last_updated";
	}

	/// <summary>
	/// Creates the orchestrator from two raw <see cref="ElasticsearchTypeContext"/> instances.
	/// Batch tracking delegates and field names are read from the primary context.
	/// </summary>
	public IncrementalSyncOrchestrator(ITransport transport, ElasticsearchTypeContext primary, ElasticsearchTypeContext secondary) : base(
			transport,
			primary,
			secondary,
			primary.SetBatchIndexDate,
			primary.SetLastUpdated
		)
	{
		if (primary.BatchIndexDateFieldName != null)
			BatchIndexDateField = primary.BatchIndexDateFieldName;
		if (primary.LastUpdatedFieldName != null)
			LastUpdatedField = primary.LastUpdatedFieldName;
	}

	/// <summary> The field name used for last-updated range queries. </summary>
	public string LastUpdatedField { get; init; } = "last_updated";

	/// <summary> The field name used for batch-index-date range queries. </summary>
	public string BatchIndexDateField { get; init; } = "batch_index_date";

	/// <summary>
	/// When <c>true</c>, a document whose content hash matches the stored one is still replaced with the
	/// incoming document (including fresh batch tracking fields) instead of only refreshing the batch index date.
	/// The stored content hash stays deterministic, so the next run without this flag matches again and skips unchanged documents.
	/// </summary>
	public bool ForceReindex { get; init; }

	/// <summary>
	/// The mechanism that writes the documents, such as a workflow or a job. For every document that derives from
	/// <see cref="AiIndexDocument"/> the orchestrator calls <see cref="AiIndexDocument.StampProvenance"/> with it,
	/// at the batch timestamp. Other documents are not touched.
	/// <para>
	/// A document whose content hash matches the stored one is not replaced (unless <see cref="ForceReindex"/>
	/// is set), so it keeps the provenance it has. A replaced document carries what the incoming document
	/// has: <c>created_by</c> is only set when it is empty, so a caller that reads the stored document can carry
	/// the original creator over.
	/// </para>
	/// </summary>
	public AiIndexActor? Provenance { get; init; }

	/// <summary> Optional configuration callback for the primary channel options. </summary>
	public Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; init; }

	/// <summary> Optional configuration callback for the secondary channel options. </summary>
	public Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; init; }

	/// <summary> Optional hook that runs after <see cref="IIngestRun{TEvent}.CompleteAsync"/> finishes all operations. </summary>
	public Func<OrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; init; }

	/// <summary>
	/// Callback invoked on each progress poll during a server-side _reindex step.
	/// The string parameter is a label identifying the step (e.g. "reindex-updates", "reindex-deletes").
	/// </summary>
	public Action<string, ReindexProgress>? OnReindexProgress { get; init; }

	/// <summary>
	/// Callback invoked on each progress poll during a _delete_by_query step.
	/// The string parameter is a label identifying the step (e.g. "cleanup").
	/// </summary>
	public Action<string, DeleteByQueryProgress>? OnDeleteByQueryProgress { get; init; }

	/// <summary>
	/// Callback invoked when a rollover decision is made for an index during <see cref="IIngestRun{TEvent}.StartAsync"/>.
	/// Fired once for the primary and once for the secondary index.
	/// </summary>
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; init; }

	protected override bool IsDelta => false;

	protected override async Task<IIngestRunContext> StartCoreAsync(BootstrapMethod method, CancellationToken ctx)
	{
		// 1. Run pre-bootstrap tasks
		foreach (var task in _preBootstrapTasks)
			await task(_transport, ctx).ConfigureAwait(false);

		_primaryWriteAlias = ResolvePrimaryWriteAlias();
		_secondaryWriteAlias = ResolveSecondaryWriteAlias();
		var start = await new SyncStart<TEvent>
		{
			Transport = _transport,
			PrimaryTypeContext = _primaryTypeContext,
			SecondaryTypeContext = _secondaryTypeContext,
			PrimaryWriteAlias = _primaryWriteAlias!,
			SecondaryWriteAlias = _secondaryWriteAlias!,
			BatchTimestamp = _batchTimestamp,
			BatchIndexDateField = BatchIndexDateField,
			Method = method,
			ForceReindex = ForceReindex,
			ConfigurePrimary = ConfigurePrimary,
			ConfigureSecondary = ConfigureSecondary,
			OnRolloverDecision = OnRolloverDecision,
		}.RunAsync(c => _primaryChannel = c, c => _secondaryChannel = c, ctx).ConfigureAwait(false);
		_strategy = start.Strategy;
		_primaryIndexName = start.PrimaryIndexName;
		_secondaryIndexName = start.SecondaryIndexName;
		_secondaryReindexTarget = start.SecondaryReindexTarget;
		_reindexCutoff = start.ReindexCutoff;
		var primaryRolledOver = start.PrimaryRolledOver;
		var secondaryRolledOver = start.SecondaryRolledOver;
		var primaryRolloverInfo = start.PrimaryRollover;
		var secondaryRolloverInfo = start.SecondaryRollover;
		_primaryRolledOver = primaryRolledOver;

		_context = BuildContext(primaryRolloverInfo, secondaryRolloverInfo);
		await RunStepsAsync(PrepareSteps, null, ctx).ConfigureAwait(false);
		return _context;
	}


	protected override async Task<bool> CompleteCoreAsync(TimeSpan? drainMaxWait, CancellationToken ctx)
	{

		// 1. Drain every channel that receives documents before anything changes: an alias switch or a delete is only right when all of them arrived
		if (
			!await OrchestratorSteps.DrainReceivingChannelsAsync(
				_primaryChannel!,
				_strategy == IngestSyncStrategy.Multiplex ? _secondaryChannel : null,
				drainMaxWait,
				ctx
			).ConfigureAwait(false)
		)
			return false;

		var completion = CreateCompletion();
		await completion.RunAsync(completion.IncrementalPlan(_strategy), ctx).ConfigureAwait(false);
		await RunStepsAsync(CompleteSteps, _journal, ctx).ConfigureAwait(false);

		// Post-complete hook
		if (OnPostComplete != null && _context != null)
			await OnPostComplete(_context, _transport, ctx).ConfigureAwait(false);

		return true;
	}

	/// <summary> Drain all registered channels, waiting for pending data to be flushed. </summary>
	/// <returns><c>true</c> when every channel drained within <paramref name="maxWait"/>.</returns>
	public async Task<bool> DrainAllAsync(TimeSpan? maxWait = null, CancellationToken ctx = default)
	{
		EnsureStarted();
		var drained = await _primaryChannel!.WaitForDrainAsync(maxWait, ctx).ConfigureAwait(false);
		if (_strategy == IngestSyncStrategy.Multiplex)
			drained &= await _secondaryChannel!.WaitForDrainAsync(maxWait, ctx).ConfigureAwait(false);
		return drained;
	}

	/// <summary> Refresh all registered channels' targets. </summary>
	public async Task<bool> RefreshAllAsync(CancellationToken ctx = default)
	{
		EnsureStarted();
		if (!await _primaryChannel!.RefreshAsync(ctx).ConfigureAwait(false))
			return false;
		return await _secondaryChannel!.RefreshAsync(ctx).ConfigureAwait(false);
	}

	/// <summary> Apply aliases for all registered channels. </summary>
	public async Task<bool> ApplyAllAliasesAsync(CancellationToken ctx = default)
	{
		EnsureStarted();
		if (!await _primaryChannel!.ApplyAliasesAsync(_primaryIndexName!, ctx).ConfigureAwait(false))
			return false;
		return await _secondaryChannel!.ApplyAliasesAsync(_secondaryIndexName!, ctx).ConfigureAwait(false);
	}

	// ── Private helpers ───────────────────────────────────────────────────

	/// <summary>
	/// Builds the scripted upsert used for the primary channel. On a hash match the default only refreshes the
	/// batch index date; with <paramref name="forceReindex"/> the stored document is replaced by the incoming one.
	/// </summary>
	internal static HashedBulkUpdate CreateHashMatchUpdate(
		string hashField,
		string combinedHash,
		string batchIndexDateField,
		DateTimeOffset batchTimestamp,
		bool forceReindex
	)
	{
		var matchScript = forceReindex
			? $"ctx._source = params.doc; ctx._source.{hashField} = params.hash"
			: $"ctx._source.{batchIndexDateField} = params.{batchIndexDateField}";
		return new HashedBulkUpdate(
			hashField,
			combinedHash,
			matchScript,
			new Dictionary<string, string>
			{
				[batchIndexDateField] = batchTimestamp.ToString("o")
			}
		);
	}

	protected override void StampDocument(TEvent item)
	{
		_setBatchIndexDate?.Invoke(item, _batchTimestamp);
		_setLastUpdated?.Invoke(item, _batchTimestamp);
		if (Provenance != null && item is AiIndexDocument document)
			document.StampProvenance(Provenance, _batchTimestamp);
	}

	private OrchestratorContext<TEvent> BuildContext(IndexRolloverInfo primaryRollover, IndexRolloverInfo secondaryRollover) =>
		new()
		{
			Strategy = _strategy,
			BatchTimestamp = _batchTimestamp,
			PrimaryWriteAlias = _primaryWriteAlias!,
			SecondaryWriteAlias = _secondaryWriteAlias!,
			PrimaryReadAlias = _primaryTypeContext.ResolveReadTarget(),
			SecondaryReadAlias = _secondaryTypeContext.ResolveReadTarget(),
			PrimaryRollover = primaryRollover,
			SecondaryRollover = secondaryRollover,
		};

	private string ResolvePrimaryWriteAlias() => _primaryTypeContext.ResolveWriteAlias();

	private string ResolveSecondaryWriteAlias() => _secondaryTypeContext.ResolveWriteAlias();

	private SyncCompletion<TEvent> CreateCompletion() =>
		new()
		{
			Transport = _transport,
			Journal = _journal,
			Primary = _primaryChannel!,
			Secondary = _secondaryChannel!,
			PrimaryWriteAlias = _primaryWriteAlias!,
			SecondaryWriteAlias = _secondaryWriteAlias!,
			PrimaryIndexName = _primaryIndexName!,
			SecondaryIndexName = _secondaryIndexName!,
			SecondaryReindexTarget = _secondaryReindexTarget,
			ReindexCutoff = _reindexCutoff,
			BatchTimestamp = _batchTimestamp,
			LastUpdatedField = LastUpdatedField,
			BatchIndexDateField = BatchIndexDateField,
			PrimaryRolledOver = _primaryRolledOver,
			OnReindexProgress = OnReindexProgress,
			OnDeleteByQueryProgress = OnDeleteByQueryProgress,
		};

	private Task<string?> ResolveExistingIndexAsync(string alias, CancellationToken ctx) => SyncOps.ResolveExistingIndexAsync(_transport, alias, ctx);

	private Task<(string? Index, string? Hash)> TryResolveReusableIndexAsync(ElasticsearchTypeContext tc, string writeAlias, CancellationToken ctx) =>
		SyncOps.TryResolveReusableIndexAsync(_transport, tc, writeAlias, ctx);

	private Task<DateTimeOffset> QueryMaxBatchDateAsync(string index, CancellationToken ctx) =>
		SyncOps.QueryMaxBatchDateAsync(_transport, index, BatchIndexDateField, ctx);


}
