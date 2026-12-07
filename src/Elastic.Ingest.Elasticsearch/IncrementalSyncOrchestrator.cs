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
/// Context returned by <see cref="IncrementalSyncOrchestrator{TEvent}.StartAsync"/> and passed
/// to <see cref="IncrementalSyncOrchestrator{TEvent}.OnPostComplete"/> hooks.
/// </summary>
public class OrchestratorContext<TEvent> : ISyncOrchestratorContext where TEvent : class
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
public class IncrementalSyncOrchestrator<TEvent> : ISyncOrchestrator<TEvent> where TEvent : class
{
	private readonly ITransport _transport;
	private readonly ElasticsearchTypeContext _primaryTypeContext;
	private readonly ElasticsearchTypeContext _secondaryTypeContext;
	private DateTimeOffset _batchTimestamp = DateTimeOffset.UtcNow;
	private readonly List<Func<ITransport, CancellationToken, Task>> _preBootstrapTasks = new();
	private readonly Action<TEvent, DateTimeOffset>? _setBatchIndexDate;
	private readonly Action<TEvent, DateTimeOffset>? _setLastUpdated;

	private readonly OrchestratorLifecycle _lifecycle = new();
	private IngestChannel<TEvent>? _primaryChannel;
	private IngestChannel<TEvent>? _secondaryChannel;
	private IngestSyncStrategy _strategy = IngestSyncStrategy.Multiplex;

	private string? _primaryWriteAlias;
	private string? _secondaryWriteAlias;
	private string? _primaryIndexName;
	private string? _secondaryIndexName;
	private string? _secondaryReindexTarget;
	private DateTimeOffset _reindexCutoff;
	private bool _primaryRolledOver;
	private OrchestratorContext<TEvent>? _context;

	/// <summary>
	/// Creates the orchestrator from two <see cref="IStaticMappingResolver{T}"/> instances
	/// (one per index target). Each resolver carries its own <see cref="ElasticsearchTypeContext"/>
	/// with fully configured <see cref="IndexStrategy"/> and <see cref="SearchStrategy"/>.
	/// Batch tracking field names and setter delegates are resolved from the primary resolver.
	/// </summary>
	public IncrementalSyncOrchestrator(ITransport transport, IStaticMappingResolver<TEvent> primary, IStaticMappingResolver<TEvent> secondary)
	{
		_transport = transport;
		_setBatchIndexDate = primary.SetBatchIndexDate;
		_setLastUpdated = primary.SetLastUpdated;

		BatchIndexDateField = primary.BatchIndexDateFieldName ?? "batch_index_date";
		LastUpdatedField = primary.LastUpdatedFieldName ?? "last_updated";

		_primaryTypeContext = primary.Context with
		{
			IndexPatternUseBatchDate = true
		};
		_secondaryTypeContext = secondary.Context with
		{
			IndexPatternUseBatchDate = true
		};
	}

	/// <summary>
	/// Creates the orchestrator from two raw <see cref="ElasticsearchTypeContext"/> instances.
	/// Batch tracking delegates and field names are read from the primary context.
	/// </summary>
	public IncrementalSyncOrchestrator(ITransport transport, ElasticsearchTypeContext primary, ElasticsearchTypeContext secondary)
	{
		_transport = transport;
		_primaryTypeContext = primary with
		{
			IndexPatternUseBatchDate = true
		};
		_secondaryTypeContext = secondary with
		{
			IndexPatternUseBatchDate = true
		};
		_setBatchIndexDate = primary.SetBatchIndexDate;
		_setLastUpdated = primary.SetLastUpdated;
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

	/// <summary> Optional hook that runs after <see cref="CompleteAsync"/> finishes all operations. </summary>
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
	/// Callback invoked when a rollover decision is made for an index during <see cref="StartAsync"/>.
	/// Fired once for the primary and once for the secondary index.
	/// </summary>
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; init; }

	/// <summary> The resolved ingest strategy after <see cref="StartAsync"/> completes. </summary>
	public IngestSyncStrategy Strategy => _strategy;

	/// <summary> The batch timestamp assigned when the orchestrator was created. </summary>
	public DateTimeOffset BatchTimestamp => _batchTimestamp;

	/// <summary>
	/// Replaces the batch timestamp, which is the time the orchestrator was created by default. The index of a run is named after it to the
	/// second, so tests that run several syncs in a second need to give each its own.
	/// </summary>
	internal DateTimeOffset FixedBatchTimestamp { init => _batchTimestamp = value; }

	/// <summary>
	/// Adds a task that runs before channel bootstrap (e.g., creating synonym sets or query rules).
	/// </summary>
	public ISyncOrchestrator<TEvent> AddPreBootstrapTask(Func<ITransport, CancellationToken, Task> task)
	{
		_preBootstrapTasks.Add(task);
		return this;
	}

	/// <summary>
	/// Creates channels, runs bootstrap, and determines the ingest strategy.
	/// Returns the orchestrator context with resolved aliases, strategy, and rollover info.
	/// If the secondary alias already exists, Reindex is used. When the secondary's template
	/// hash changed, a new backing index is created and all data is reindexed from primary.
	/// Multiplex (write to both) is only used when creating entirely new backing indices.
	/// </summary>
	public async Task<ISyncOrchestratorContext> StartAsync(BootstrapMethod method, CancellationToken ctx = default) =>
		await _lifecycle.StartAsync(() => StartCoreAsync(method, ctx), () =>
		{
			_primaryChannel?.Dispose();
			_secondaryChannel?.Dispose();
			_primaryChannel = null;
			_secondaryChannel = null;
		}).ConfigureAwait(false);

	private async Task<ISyncOrchestratorContext> StartCoreAsync(BootstrapMethod method, CancellationToken ctx = default)
	{
		// 1. Run pre-bootstrap tasks
		foreach (var task in _preBootstrapTasks)
			await task(_transport, ctx).ConfigureAwait(false);

		// 2. Detect index reuse for primary: if the template hash already matches
		//    and the -latest alias exists, write to the existing concrete index
		//    instead of creating a new date-stamped one.
		_primaryWriteAlias = ResolvePrimaryWriteAlias();
		var (reusePrimary, reusePrimaryHash) = await TryResolveReusableIndexAsync(_primaryTypeContext, _primaryWriteAlias, ctx).ConfigureAwait(false);

		var primaryOpts = new IngestChannelOptions<TEvent>(_transport, _primaryTypeContext, _batchTimestamp, indexNameOverride: reusePrimary)
		{
			PatchExistingIndexOnlyWithHash = reusePrimary != null ? reusePrimaryHash : null
		};
		ConfigurePrimary?.Invoke(primaryOpts);
		_primaryChannel = new IngestChannel<TEvent>(primaryOpts);

		if (
			_primaryTypeContext.GetContentHash != null &&
			_primaryChannel.Options.Strategy.DocumentIngest is TypeContextIndexIngestStrategy<TEvent> primaryStrategy
		)
		{
			primaryStrategy.HashInfoFactory =
				(_, fieldName, combinedHash) => CreateHashMatchUpdate(fieldName, combinedHash, BatchIndexDateField, _batchTimestamp, ForceReindex);
		}

		var primaryMeta = await _primaryChannel.GetIndexTemplateMetaAsync(ctx).ConfigureAwait(false);
		var primaryServerHash = primaryMeta.Hash ?? string.Empty;
		await _primaryChannel.BootstrapElasticsearchAsync(method, ctx).ConfigureAwait(false);

		// If we optimistically chose reuse but the hash now differs (template evolved), or the index has fields of another type than
		// the mapping wants (only a new index can change those), fall back to a new date-stamped index.
		if (reusePrimary != null && (primaryServerHash != _primaryChannel.ChannelHash || _primaryChannel.MappingConflicts.Count > 0))
		{
			_primaryChannel.Dispose();
			primaryOpts = new IngestChannelOptions<TEvent>(_transport, _primaryTypeContext, _batchTimestamp);
			ConfigurePrimary?.Invoke(primaryOpts);
			_primaryChannel = new IngestChannel<TEvent>(primaryOpts);
			await _primaryChannel.BootstrapElasticsearchAsync(method, ctx).ConfigureAwait(false);
			reusePrimary = null;
		}

		_primaryIndexName = _primaryChannel.IndexName;
		var primaryRolledOver = primaryServerHash != _primaryChannel.ChannelHash;
		if (primaryRolledOver)
			_strategy = IngestSyncStrategy.Multiplex;

		_primaryRolledOver = primaryRolledOver;
		var primaryRolloverInfo = new IndexRolloverInfo("primary", _primaryChannel.ChannelHash, primaryServerHash, primaryRolledOver);
		OnRolloverDecision?.Invoke(primaryRolloverInfo);

		// 3. Check secondary alias existence
		_secondaryWriteAlias = ResolveSecondaryWriteAlias();
		var secondaryExists = await Probe.ExistsAsync(_transport, _secondaryWriteAlias, ctx).ConfigureAwait(false);

		// 4. Detect index reuse for secondary (same logic as primary).
		var secondaryTc = _secondaryTypeContext with
		{
			GetContentHash = null
		};
		var (reuseSecondary, reuseSecondaryHash) = await TryResolveReusableIndexAsync(_secondaryTypeContext, _secondaryWriteAlias, ctx).ConfigureAwait(false);

		var secondaryOpts = new IngestChannelOptions<TEvent>(_transport, secondaryTc, _batchTimestamp, indexNameOverride: reuseSecondary)
		{
			PatchExistingIndexOnlyWithHash = reuseSecondary != null ? reuseSecondaryHash : null
		};
		ConfigureSecondary?.Invoke(secondaryOpts);
		_secondaryChannel = new IngestChannel<TEvent>(secondaryOpts);

		_secondaryIndexName = _secondaryChannel.IndexName;
		var secondaryMeta = await _secondaryChannel.GetIndexTemplateMetaAsync(ctx).ConfigureAwait(false);
		var secondaryServerHash = secondaryMeta.Hash ?? string.Empty;
		await _secondaryChannel.BootstrapElasticsearchAsync(method, ctx).ConfigureAwait(false);

		if (reuseSecondary != null && (secondaryServerHash != _secondaryChannel.ChannelHash || _secondaryChannel.MappingConflicts.Count > 0))
		{
			_secondaryChannel.Dispose();
			secondaryOpts = new IngestChannelOptions<TEvent>(_transport, secondaryTc, _batchTimestamp);
			ConfigureSecondary?.Invoke(secondaryOpts);
			_secondaryChannel = new IngestChannel<TEvent>(secondaryOpts);
			await _secondaryChannel.BootstrapElasticsearchAsync(method, ctx).ConfigureAwait(false);
			_secondaryIndexName = _secondaryChannel.IndexName;
			reuseSecondary = null;
		}

		var secondaryRolledOver = secondaryServerHash != _secondaryChannel.ChannelHash;

		// 5. If the secondary alias already exists we must use Reindex — Multiplex
		// would write directly to the secondary via scripted bulk upserts, which
		// fails on indices containing semantic_text fields.
		// Exception: when both indices rolled over, both backing indices are fresh
		// so Multiplex is safe and avoids an unnecessary full reindex.
		if (secondaryExists && !secondaryRolledOver)
			_strategy = IngestSyncStrategy.Reindex;
		else if (primaryRolledOver || secondaryRolledOver)
			_strategy = IngestSyncStrategy.Multiplex;

		var secondaryRolloverInfo = new IndexRolloverInfo("secondary", _secondaryChannel.ChannelHash, secondaryServerHash, secondaryRolledOver);
		OnRolloverDecision?.Invoke(secondaryRolloverInfo);

		// 6. Resolve reindex target and cutoff for Reindex mode.
		if (_strategy == IngestSyncStrategy.Reindex)
		{
			// Reindex mode means the secondary exists and did not roll over (see above), so it is reindexed in place.
			_secondaryReindexTarget = await ResolveExistingIndexAsync(_secondaryWriteAlias, ctx).ConfigureAwait(false);
			_reindexCutoff = await QueryMaxBatchDateAsync(_secondaryWriteAlias!, ctx).ConfigureAwait(false);
		}

		_context = BuildContext(primaryRolloverInfo, secondaryRolloverInfo);
		return _context;
	}

	/// <inheritdoc />
	public bool TryWrite(TEvent item)
	{
		EnsureStarted();
		StampDocument(item);
		if (_strategy == IngestSyncStrategy.Multiplex)
			return _primaryChannel!.TryWrite(item) && _secondaryChannel!.TryWrite(item);
		return _primaryChannel!.TryWrite(item);
	}

	/// <inheritdoc />
	public Task<bool> WaitToWriteAsync(TEvent item, CancellationToken ctx = default)
	{
		EnsureStarted();
		StampDocument(item);
		if (_strategy == IngestSyncStrategy.Multiplex)
			return WaitToWriteBothAsync(item, ctx);
		return _primaryChannel!.WaitToWriteAsync(item, ctx);
	}

	/// <inheritdoc />
	public bool TryWriteMany(IEnumerable<TEvent> events)
	{
		EnsureStarted();
		var allWritten = true;
		foreach (var e in events)
		{
			if (!TryWrite(e))
				allWritten = false;
		}
		return allWritten;
	}

	/// <inheritdoc />
	public async Task<bool> WaitToWriteManyAsync(IEnumerable<TEvent> events, CancellationToken ctx = default)
	{
		EnsureStarted();
		var allWritten = true;
		foreach (var e in events)
		{
			if (!await WaitToWriteAsync(e, ctx).ConfigureAwait(false))
				allWritten = false;
		}
		return allWritten;
	}

	/// <inheritdoc />
	public IChannelDiagnosticsListener? DiagnosticsListener => null;

	/// <summary>
	/// Drains both channels, then performs reindex/delete-by-query (Reindex mode) or
	/// delete-old + alias (Multiplex mode), then runs the post-complete hook.
	/// <para>Returns <c>false</c> without changing anything when a channel did not drain within <paramref name="drainMaxWait"/>:
	/// deleting old documents or switching aliases is only right when every document of the run reached Elasticsearch.</para>
	/// </summary>
	public async Task<bool> CompleteAsync(TimeSpan? drainMaxWait = null, CancellationToken ctx = default) =>
		await _lifecycle.CompleteAsync(GetType().Name, () => CompleteCoreAsync(drainMaxWait, ctx)).ConfigureAwait(false);

	private async Task<bool> CompleteCoreAsync(TimeSpan? drainMaxWait, CancellationToken ctx)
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

		// 2. Refresh + alias primary
		TaskFailure.Require(await _primaryChannel!.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the primary");
		TaskFailure.Require(await _primaryChannel.ApplyAliasesAsync(_primaryIndexName!, ctx).ConfigureAwait(false), "alias switch of the primary");

		if (_strategy == IngestSyncStrategy.Multiplex)
		{
			// 2a. Refresh + alias secondary
			TaskFailure.Require(await _secondaryChannel!.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the secondary");
			TaskFailure.Require(await _secondaryChannel.ApplyAliasesAsync(_secondaryIndexName!, ctx).ConfigureAwait(false), "alias switch of the secondary");

			// 3. Delete old from primary
			await DeleteOldDocumentsAsync("primary-cleanup", _primaryWriteAlias!, ctx).ConfigureAwait(false);
			TaskFailure.Require(await _primaryChannel.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the primary");
		}
		else // Reindex strategy
		{
			// 2b. Ensure secondary target exists
			var secondaryTarget = _secondaryReindexTarget;
			if (!await Probe.ExistsAsync(_transport, _secondaryWriteAlias!, ctx).ConfigureAwait(false))
			{
				await _secondaryChannel!.BootstrapElasticsearchAsync(BootstrapMethod.Failure, ctx).ConfigureAwait(false);
				secondaryTarget = _secondaryWriteAlias;
				await _transport.PutAsync<StringResponse>(secondaryTarget!, PostData.String("{}"), ctx).ConfigureAwait(false);
			}

			if (string.IsNullOrEmpty(secondaryTarget))
				secondaryTarget = _secondaryWriteAlias;

			// 3. Reindex updates: last_updated > reindexCutoff (max batch_index_date from secondary).
			//    Strict "gt" because docs whose last_updated equals the cutoff were already
			//    reindexed in the previous batch — re-reindexing them would wipe AI-enriched fields.
			await ReindexAsync(
				"reindex-updates",
				_primaryWriteAlias!,
				secondaryTarget!,
				BuildRangeQuery(LastUpdatedField, "gt", _reindexCutoff),
				ctx
			).ConfigureAwait(false);

			// 4. Reindex deletions: batch_index_date < batchTimestamp → delete script
			if (_primaryRolledOver)
			{
				// The primary is a new index: it never held the documents this run did not send, so deleting from it what is older than the run
				// finds nothing. But every document it holds is new, so step 3 copied all of them with this run's batch date to the secondary,
				// and whatever is older than that in the secondary is what the run did not send.
				await DeleteOldDocumentsAsync("secondary-cleanup", secondaryTarget!, ctx).ConfigureAwait(false);
			}
			else
			{
				await ReindexWithDeleteScriptAsync(
					"reindex-deletes",
					_primaryWriteAlias!,
					secondaryTarget!,
					BuildRangeQuery(BatchIndexDateField, "lt"),
					ctx
				).ConfigureAwait(false);
			}

			// 5. Delete old from primary
			await DeleteOldDocumentsAsync("primary-cleanup", _primaryWriteAlias!, ctx).ConfigureAwait(false);

			// 6. Apply aliases
			TaskFailure.Require(await _primaryChannel.ApplyAliasesAsync(_primaryIndexName!, ctx).ConfigureAwait(false), "alias switch of the primary");
			TaskFailure.Require(await _secondaryChannel!.ApplyAliasesAsync(_secondaryIndexName!, ctx).ConfigureAwait(false), "alias switch of the secondary");

			// 7. Refresh both
			TaskFailure.Require(await _primaryChannel.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the primary");
			TaskFailure.Require(await _secondaryChannel.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the secondary");
		}

		// 8. Post-complete hook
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

	/// <inheritdoc />
	public void Dispose()
	{
		_lifecycle.MarkDisposed();
		_primaryChannel?.Dispose();
		_secondaryChannel?.Dispose();
		GC.SuppressFinalize(this);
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

	private void StampDocument(TEvent item)
	{
		_setBatchIndexDate?.Invoke(item, _batchTimestamp);
		_setLastUpdated?.Invoke(item, _batchTimestamp);
		if (Provenance != null && item is AiIndexDocument document)
			document.StampProvenance(Provenance, _batchTimestamp);
	}

	private async Task<bool> WaitToWriteBothAsync(TEvent item, CancellationToken ctx)
	{
		var primary = await _primaryChannel!.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
		var secondary = await _secondaryChannel!.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
		return primary && secondary;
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

	private async Task<DateTimeOffset> QueryMaxBatchDateAsync(string index, CancellationToken ctx)
	{
		var body =
			$$"""
		{
			"size": 0,
			"aggs": { "max_batch": { "max": { "field": "{{BatchIndexDateField}}" } } }
		}
		""";
		var response = await _transport.RequestAsync<StringResponse>(
			HttpMethod.POST,
			$"{index}/_search",
			PostData.String(body),
			cancellationToken: ctx
		).ConfigureAwait(false);

		if (response.ApiCallDetails.HttpStatusCode is not 200)
			return DateTimeOffset.MinValue;

		using var doc = JsonDocument.Parse(response.Body);
		if (
			doc.RootElement.TryGetProperty("aggregations", out var aggs) && aggs.TryGetProperty("max_batch", out var maxBatch) && maxBatch.TryGetProperty(
				"value_as_string",
				out var valueStr
			)
		)
		{
			if (DateTimeOffset.TryParse(valueStr.GetString(), out var parsed))
				return parsed;
		}

		return DateTimeOffset.MinValue;
	}

	private async Task<string?> ResolveExistingIndexAsync(string alias, CancellationToken ctx)
	{
		var rq = new RequestConfiguration
		{
			Accept = "text/plain"
		};
		var response = await _transport.RequestAsync<StringResponse>(HttpMethod.GET, $"_cat/aliases/{alias}?h=index", null, rq, ctx).ConfigureAwait(false);
		if (!Probe.Interpret(response.ApiCallDetails, $"_cat/aliases/{alias}"))
			return null;
		var indices = (response.Body ?? string.Empty).Split(
			[
				'\r',
				'\n'
			],
			StringSplitOptions.RemoveEmptyEntries
		);
		if (indices.Length > 1)
			throw new InvalidOperationException(
				$"The alias '{alias}' points at {indices.Length} indices ({string.Join(", ", indices)}); a run cannot tell which one it replaces. Remove the alias from all but one of them."
			);
		return indices.Length == 0 ? null : indices[0].Trim();
	}

	private async Task<(string? Index, string? Hash)> TryResolveReusableIndexAsync(ElasticsearchTypeContext tc, string writeAlias, CancellationToken ctx)
	{
		if (tc.IndexStrategy?.DatePattern == null)
			return (null, null);

		if (!await Probe.ExistsAsync(_transport, writeAlias, ctx).ConfigureAwait(false))
			return (null, null);

		var templateName = $"{tc.IndexStrategy.WriteTarget}-template";
		var meta = await Strategies.TemplateMetadataHelper.FetchMetaOrThrowAsync(_transport, templateName, ctx).ConfigureAwait(false);

		if (string.IsNullOrEmpty(meta.Hash))
			return (null, null);

		return (await ResolveExistingIndexAsync(writeAlias, ctx).ConfigureAwait(false), meta.Hash);
	}

	private async Task ReindexAsync(string label, string source, string dest, string query, CancellationToken ctx)
	{
		var reindex = new ServerReindex(
			_transport,
			new ServerReindexOptions
			{
				TimeProvider = _primaryChannel!.Options.BufferOptions.TimeProvider,
				Source = source,
				Destination = dest,
				Query = query,
			}
		);
		await foreach (var progress in reindex.MonitorAsync(ctx).ConfigureAwait(false))
		{
			OnReindexProgress?.Invoke(label, progress);
			TaskFailure.ThrowIfFailed(label, progress.IsCompleted, progress.Error);
		}
	}

	private async Task ReindexWithDeleteScriptAsync(string label, string source, string dest, string query, CancellationToken ctx)
	{
		var body =
			$$"""
		{
			"source": { "index": "{{source}}", "query": {{query}} },
			"dest": { "index": "{{dest}}", "op_type": "index" },
			"script": { "source": "ctx.op = 'delete'", "lang": "painless" }
		}
		""";
		var reindex = new ServerReindex(
			_transport,
			new ServerReindexOptions
			{
				TimeProvider = _primaryChannel!.Options.BufferOptions.TimeProvider,
				Source = source,
				Destination = dest,
				Body = body,
			}
		);
		await foreach (var progress in reindex.MonitorAsync(ctx).ConfigureAwait(false))
		{
			OnReindexProgress?.Invoke(label, progress);
			TaskFailure.ThrowIfFailed(label, progress.IsCompleted, progress.Error);
		}
	}

	private async Task DeleteOldDocumentsAsync(string label, string alias, CancellationToken ctx)
	{
		var query = BuildRangeQuery(BatchIndexDateField, "lt");
		var dbq = new DeleteByQuery(
			_transport,
			new DeleteByQueryOptions
			{
				TimeProvider = _primaryChannel!.Options.BufferOptions.TimeProvider,
				Index = alias,
				QueryBody = query,
			}
		);
		await foreach (var progress in dbq.MonitorAsync(ctx).ConfigureAwait(false))
		{
			OnDeleteByQueryProgress?.Invoke(label, progress);
			TaskFailure.ThrowIfFailed(label, progress.IsCompleted, progress.Error);
		}
	}

	private string BuildRangeQuery(string field, string op, DateTimeOffset? timestamp = null) =>
		$$"""{ "range": { "{{field}}": { "{{op}}": "{{timestamp ?? _batchTimestamp:o}}" } } }""";

	private void EnsureStarted() => _lifecycle.EnsureStarted();
}
