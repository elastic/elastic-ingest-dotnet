// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
/// Orchestrates two Elasticsearch channels (primary + secondary) for delta-only sources that emit
/// additions and updates but never a full snapshot.
/// <para>
/// Unlike <see cref="IncrementalSyncOrchestrator{TEvent}"/>, this orchestrator does NOT use
/// <c>batch_index_date</c> to reap stale documents — not re-sending a document in a run means it
/// stays in the index, not that it was deleted.
/// </para>
/// <para>
/// When a mapping hash change causes a rollover (new backing index), <see cref="IIngestRun{TEvent}.StartAsync"/>
/// detects it and populates <see cref="DeltaOrchestratorContext{TEvent}.PendingRolloverBackfills"/>.
/// Consumers must call <see cref="BackfillRolledOverIndicesAsync"/> before any <see cref="IIngestRun{TEvent}.TryWrite"/>
/// to copy historical data into the new index. The method is safe to call unconditionally — it is a
/// noop when no rollover occurred.
/// </para>
/// </summary>
internal class DeltaSyncOrchestrator<TEvent> : SyncRun<TEvent>, IDeltaIngestRun<TEvent> where TEvent : class
{
	private readonly RolloverBackfills _backfills = new();

	// Write aliases that need an atomic swap in CompleteAsync because bootstrap created a new
	// backing index alongside an old one, leaving the write alias pointing to both.
	private readonly List<(string WriteAlias, string WriteTarget, string NewIndex)> _writeAliasSwaps = [];

	private DeltaOrchestratorContext<TEvent>? _context;

	/// <summary>
	/// Creates the orchestrator from two <see cref="IStaticMappingResolver{T}"/> instances.
	/// Throws <see cref="ArgumentException"/> if the primary resolver lacks <c>[BatchIndexDate]</c>
	/// or <c>[LastUpdated]</c> setters (required for the <c>reindex-updates</c> cutoff).
	/// </summary>
	public DeltaSyncOrchestrator(ITransport transport, IStaticMappingResolver<TEvent> primary, IStaticMappingResolver<TEvent> secondary) : base(
			transport,
			primary.Context,
			secondary.Context,
			primary.SetBatchIndexDate,
			primary.SetLastUpdated
		)
	{
		EnsureHasBatchFields(primary.SetBatchIndexDate, primary.SetLastUpdated, nameof(primary));
		BatchIndexDateField = primary.BatchIndexDateFieldName ?? "batch_index_date";
		LastUpdatedField = primary.LastUpdatedFieldName ?? "last_updated";
	}

	/// <summary>
	/// Creates the orchestrator from two raw <see cref="ElasticsearchTypeContext"/> instances.
	/// Throws <see cref="ArgumentException"/> if the primary context lacks <c>[BatchIndexDate]</c>
	/// or <c>[LastUpdated]</c> setters (required for the <c>reindex-updates</c> cutoff).
	/// </summary>
	public DeltaSyncOrchestrator(ITransport transport, ElasticsearchTypeContext primary, ElasticsearchTypeContext secondary) : base(
			transport,
			primary,
			secondary,
			primary.SetBatchIndexDate,
			primary.SetLastUpdated
		)
	{
		EnsureHasBatchFields(primary.SetBatchIndexDate, primary.SetLastUpdated, nameof(primary));
		if (primary.BatchIndexDateFieldName != null)
			BatchIndexDateField = primary.BatchIndexDateFieldName;
		if (primary.LastUpdatedFieldName != null)
			LastUpdatedField = primary.LastUpdatedFieldName;
	}

	// ── Init-only knobs ──────────────────────────────────────────────────

	/// <summary>The field name used for last-updated range queries in the reindex-updates step.</summary>
	public string LastUpdatedField { get; init; } = "last_updated";

	/// <summary>The field name stamped on each document for observability and the reindex-updates cutoff.</summary>
	public string BatchIndexDateField { get; init; } = "batch_index_date";

	/// <summary>
	/// The mechanism that writes the documents, such as a workflow or a job. For every document that derives from
	/// <see cref="AiIndexDocument"/> the orchestrator calls <see cref="AiIndexDocument.StampProvenance"/> with it,
	/// at the batch timestamp. Other documents are not touched.
	/// <para>
	/// <c>created_by</c> is only set when it is empty, so a caller that reads the stored document can carry the
	/// original creator over.
	/// </para>
	/// </summary>
	public AiIndexActor? Provenance { get; init; }

	/// <summary>Optional configuration callback for the primary channel options.</summary>
	public Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; init; }

	/// <summary>Optional configuration callback for the secondary channel options.</summary>
	public Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; init; }

	/// <summary>Optional hook that runs after <see cref="IIngestRun{TEvent}.CompleteAsync"/> finishes all operations.</summary>
	public Func<DeltaOrchestratorContext<TEvent>, ITransport, CancellationToken, Task>? OnPostComplete { get; init; }

	/// <summary>
	/// Callback invoked on each progress poll during a server-side <c>_reindex</c> step.
	/// The string parameter is a label identifying the step (e.g. <c>"reindex-updates"</c>,
	/// <c>"rollover-backfill-primary"</c>).
	/// </summary>
	public Action<string, ReindexProgress>? OnReindexProgress { get; init; }

	/// <summary>
	/// Callback invoked when a rollover decision is made for an index during <see cref="IIngestRun{TEvent}.StartAsync"/>.
	/// Fired once for primary and once for secondary.
	/// </summary>
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; init; }

	// ── Diagnostics ─────────────────────────────────────────────────────

	// ── Lifecycle ────────────────────────────────────────────────────────

	protected override bool IsDelta => true;

	protected override void BeforeWrite() => EnsureNoBackfillPending();

	protected override void ProvideMore(IngestContext context) => context.Set(WorkflowKeys.RolloverBackfills, this);

	protected override async Task<IIngestRunContext> StartCoreAsync(BootstrapMethod method, CancellationToken ctx)
	{
		foreach (var task in _preBootstrapTasks)
			await task(_transport, ctx).ConfigureAwait(false);

		_primaryWriteAlias = _primaryTypeContext.ResolveWriteAlias();
		_secondaryWriteAlias = _secondaryTypeContext.ResolveWriteAlias();

		// Capture current backing indices BEFORE bootstrap creates new ones (rollover detection).
		var prevPrimaryIndex = await ResolveExistingIndexIfAliasExistsAsync(_primaryWriteAlias, ctx).ConfigureAwait(false);
		var prevSecondaryIndex = await ResolveExistingIndexIfAliasExistsAsync(_secondaryWriteAlias, ctx).ConfigureAwait(false);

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
			ForceReindex = false,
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

		// ── Detect rollover backfill needs and write-alias swaps ─────────
		// When bootstrap creates a new backing index, Elasticsearch adds the write alias
		// to the new index while the old index still carries it too (aliases can span
		// multiple indices). DeltaSyncOrchestrator has no delete-by-date sweep to
		// compensate, so we record a deferred atomic alias swap for CompleteAsync.
		var detected = new List<RolloverBackfillTask>();
		_writeAliasSwaps.Clear();

		if (primaryRolledOver && prevPrimaryIndex != null && prevPrimaryIndex != _primaryIndexName)
		{
			detected.Add(new RolloverBackfillTask("primary", prevPrimaryIndex, _primaryIndexName!));
			_writeAliasSwaps.Add((_primaryWriteAlias!, _primaryTypeContext.IndexStrategy!.WriteTarget!, _primaryIndexName!));
		}
		if (secondaryRolledOver && prevSecondaryIndex != null && prevSecondaryIndex != _secondaryIndexName)
		{
			detected.Add(new RolloverBackfillTask("secondary", prevSecondaryIndex, _secondaryIndexName!));
			_writeAliasSwaps.Add((_secondaryWriteAlias!, _secondaryTypeContext.IndexStrategy!.WriteTarget!, _secondaryIndexName!));
		}

		_backfills.Detected(detected);

		_context = new DeltaOrchestratorContext<TEvent>
		{
			Strategy = _strategy,
			BatchTimestamp = _batchTimestamp,
			PrimaryWriteAlias = _primaryWriteAlias!,
			SecondaryWriteAlias = _secondaryWriteAlias!,
			PrimaryReadAlias = _primaryTypeContext.ResolveReadTarget(),
			SecondaryReadAlias = _secondaryTypeContext.ResolveReadTarget(),
			PrimaryRollover = primaryRolloverInfo,
			SecondaryRollover = secondaryRolloverInfo,
			PendingRolloverBackfills = new List<RolloverBackfillTask>(detected),
		};
		await RunStepsAsync(PrepareSteps, null, ctx).ConfigureAwait(false);
		return _context;
	}

	/// <summary>
	/// Reindexes each detected rollover backfill task (previous backing index → new backing index),
	/// yielding progress on each poll interval. Safe to call unconditionally — yields zero items
	/// immediately when no rollover was detected.
	/// <para>
	/// Must be called and awaited to completion before any <see cref="IIngestRun{TEvent}.TryWrite"/> when
	/// <see cref="DeltaOrchestratorContext{TEvent}.PendingRolloverBackfills"/> is non-empty.
	/// </para>
	/// <para>
	/// Cancellable and resumable: if cancelled mid-reindex, the next <see cref="IIngestRun{TEvent}.StartAsync"/>
	/// will re-detect the same pending backfills (alias has not swapped yet) and re-running this
	/// method resumes from where it left off (<c>_reindex</c> with the same destination is
	/// idempotent for unchanged source documents).
	/// </para>
	/// </summary>
	public async IAsyncEnumerable<RolloverBackfillProgress> BackfillRolledOverIndicesAsync([EnumeratorCancellation] CancellationToken ct = default)
	{
		while (_backfills.Begin() is { } task)
		{
			var swapped = false;
			try
			{
				var label = $"rollover-backfill-{task.Label}";
				var reindex = new ServerReindex(
					_transport,
					new ServerReindexOptions
					{
						TimeProvider = _primaryChannel!.Options.BufferOptions.TimeProvider,
						Source = task.SourceIndex,
						Destination = task.DestinationIndex,
					}
				);
				await foreach (var p in reindex.MonitorAsync(ct).ConfigureAwait(false))
				{
					var progress = new RolloverBackfillProgress
					{
						Label = task.Label,
						SourceIndex = task.SourceIndex,
						DestinationIndex = task.DestinationIndex,
						Total = p.Total,
						Processed = p.Created + p.Updated,
						Failed = p.VersionConflicts,
						Completed = p.IsCompleted,
					};
					OnReindexProgress?.Invoke(label, p);
					TaskFailure.ThrowIfFailed(label, p.IsCompleted, p.Error);
					yield return progress;
				}

				// Backfill done: atomically move the write alias off the old index so the new
				// index is the sole backing target. Done here rather than in CompleteAsync so
				// the alias window where both old and new indices are live is as short as possible.
				var swap = _writeAliasSwaps.Find(s => s.NewIndex == task.DestinationIndex);
				if (swap != default)
					await SwapWriteAliasAsync(swap.WriteAlias, swap.WriteTarget, swap.NewIndex, ct).ConfigureAwait(false);

				_backfills.Swapped(task);
				swapped = true;
			}
			finally
			{
				if (!swapped)
					_backfills.Abandon(task);
			}
		}
	}

	protected override async Task<bool> CompleteCoreAsync(TimeSpan? drainMaxWait, CancellationToken ctx)
	{

		// every channel that receives documents drains before anything changes: an alias switch is only right when all of them arrived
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
		await completion.RunAsync(completion.DeltaPlan(_strategy), ctx).ConfigureAwait(false);
		await RunStepsAsync(CompleteSteps, _journal, ctx).ConfigureAwait(false);

		if (OnPostComplete != null && _context != null)
			await OnPostComplete(_context, _transport, ctx).ConfigureAwait(false);

		return true;
	}

	// ── Private helpers ──────────────────────────────────────────────────

	private static void EnsureHasBatchFields(object? setBatchIndexDate, object? setLastUpdated, string paramName)
	{
		if (setBatchIndexDate is null)
			throw new ArgumentException(
				"Document type lacks a [BatchIndexDate] property; " + "DeltaSyncOrchestrator requires it for the reindex-updates cutoff.",
				paramName
			);
		if (setLastUpdated is null)
			throw new ArgumentException(
				"Document type lacks a [LastUpdated] property; " + "DeltaSyncOrchestrator requires it for the reindex-updates cutoff.",
				paramName
			);
	}


	private void EnsureNoBackfillPending()
	{
		if (_backfills.WritesBlocked)
			throw new InvalidOperationException(
				$"{_backfills.Unfinished.Count} rolled-over index(es) require backfill before deltas can be accepted. " +
					"Call (and await) BackfillRolledOverIndicesAsync() first, " +
					"or check DeltaOrchestratorContext.PendingRolloverBackfills returned by StartAsync."
			);
	}

	protected override void StampDocument(TEvent item)
	{
		_setBatchIndexDate?.Invoke(item, _batchTimestamp);
		_setLastUpdated?.Invoke(item, _batchTimestamp);
		if (Provenance != null && item is AiIndexDocument document)
			document.StampProvenance(Provenance, _batchTimestamp);
	}

	private async Task<string?> ResolveExistingIndexIfAliasExistsAsync(string alias, CancellationToken ctx)
	{
		if (!await Probe.ExistsAsync(_transport, alias, ctx).ConfigureAwait(false))
			return null;
		return await ResolveExistingIndexAsync(alias, ctx).ConfigureAwait(false);
	}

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
			OnReindexProgress = OnReindexProgress,
		};

	private Task<string?> ResolveExistingIndexAsync(string alias, CancellationToken ctx) => SyncOps.ResolveExistingIndexAsync(_transport, alias, ctx);

	private Task<(string? Index, string? Hash)> TryResolveReusableIndexAsync(ElasticsearchTypeContext tc, string writeAlias, CancellationToken ctx) =>
		SyncOps.TryResolveReusableIndexAsync(_transport, tc, writeAlias, ctx);

	private Task<DateTimeOffset> QueryMaxBatchDateAsync(string index, CancellationToken ctx) =>
		SyncOps.QueryMaxBatchDateAsync(_transport, index, BatchIndexDateField, ctx);

	/// <summary>
	/// Atomically removes <paramref name="writeAlias"/> from all <c>{writeTarget}-*</c> indices
	/// and re-adds it exclusively to <paramref name="newIndex"/>. This corrects the state left
	/// by bootstrap, which adds the alias to the new index without removing it from the old one.
	/// </summary>
	private async Task SwapWriteAliasAsync(string writeAlias, string writeTarget, string newIndex, CancellationToken ctx)
	{
		var pattern = $"{writeTarget}-*";
		var body =
			$$"""
		{
			"actions": [
				{ "remove": { "index": "{{pattern}}", "alias": "{{writeAlias}}", "must_exist": false } },
				{ "add":    { "index": "{{newIndex}}", "alias": "{{writeAlias}}" } }
			]
		}
		""";
		await _transport.RequestAsync<StringResponse>(HttpMethod.POST, "_aliases", PostData.String(body), cancellationToken: ctx).ConfigureAwait(false);
	}
}
