// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// What the incremental and the delta sync share: two channels, the lifecycle, the writes and the steps. The two differ in the plans of
/// their start and their completion, which they supply.
/// </summary>
internal abstract class SyncRun<TEvent> : IIngestRun<TEvent> where TEvent : class
{
	protected readonly ITransport _transport;
	protected readonly ElasticsearchTypeContext _primaryTypeContext;
	protected readonly ElasticsearchTypeContext _secondaryTypeContext;
	protected DateTimeOffset _batchTimestamp = DateTimeOffset.UtcNow;
	protected readonly List<Func<ITransport, CancellationToken, Task>> _preBootstrapTasks = new();
	protected readonly Action<TEvent, DateTimeOffset>? _setBatchIndexDate;
	protected readonly Action<TEvent, DateTimeOffset>? _setLastUpdated;

	protected readonly OrchestratorLifecycle _lifecycle = new();
	protected readonly CompletionJournal _journal = new();
	protected IngestChannel<TEvent>? _primaryChannel;
	protected IngestChannel<TEvent>? _secondaryChannel;
	protected IngestSyncStrategy _strategy = IngestSyncStrategy.Multiplex;

	protected string? _primaryWriteAlias;
	protected string? _secondaryWriteAlias;
	protected string? _primaryIndexName;
	protected string? _secondaryIndexName;
	protected string? _secondaryReindexTarget;
	protected DateTimeOffset _reindexCutoff;

	protected SyncRun(
		ITransport transport,
		ElasticsearchTypeContext primary,
		ElasticsearchTypeContext secondary,
		Action<TEvent, DateTimeOffset>? setBatchIndexDate,
		Action<TEvent, DateTimeOffset>? setLastUpdated
	)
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
		_setBatchIndexDate = setBatchIndexDate;
		_setLastUpdated = setLastUpdated;
	}

	/// <summary> The resolved ingest strategy after <see cref="StartAsync"/> completes. </summary>
	public IngestSyncStrategy Strategy => _strategy;

	/// <summary> The timestamp stamped on every document of this run. </summary>
	public DateTimeOffset BatchTimestamp => _batchTimestamp;

	/// <summary>Fixes the batch timestamp, for the options of a workflow and for tests.</summary>
	internal DateTimeOffset FixedBatchTimestamp { init => _batchTimestamp = value; }

	/// <summary>Steps that run when the start finished.</summary>
	internal IReadOnlyList<IIngestStep> PrepareSteps { get; init; } = [];

	/// <summary>Steps that run after the built-in completion.</summary>
	internal IReadOnlyList<IIngestStep> CompleteSteps { get; init; } = [];

	/// <summary>Whether this run never deletes what it did not send.</summary>
	protected abstract bool IsDelta { get; }

	/// <summary>The start of the run: creates the channels and decides the strategy.</summary>
	protected abstract Task<IIngestRunContext> StartCoreAsync(BootstrapMethod method, CancellationToken ctx);

	/// <summary>The completion of the run after its channels drained.</summary>
	protected abstract Task<bool> CompleteCoreAsync(TimeSpan? drainMaxWait, CancellationToken ctx);

	/// <summary>Stamps the batch fields and the provenance on a document.</summary>
	protected abstract void StampDocument(TEvent item);

	/// <summary>Runs before a write is accepted; throws when the run cannot take writes yet.</summary>
	protected virtual void BeforeWrite()
	{ }

	/// <summary>What the steps of the workflow can read, beyond the aliases and the strategy.</summary>
	protected virtual void ProvideMore(IngestContext context)
	{ }

	/// <summary>
	/// Adds a task that runs before channel bootstrap (e.g., creating synonym sets or query rules).
	/// </summary>
	public IIngestRun<TEvent> AddPreBootstrapTask(Func<ITransport, CancellationToken, Task> task)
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
	public async Task<IIngestRunContext> StartAsync(BootstrapMethod method, CancellationToken ctx = default) =>
		await _lifecycle.StartAsync(() => StartCoreAsync(method, ctx), () =>
		{
			_primaryChannel?.Dispose();
			_secondaryChannel?.Dispose();
			_primaryChannel = null;
			_secondaryChannel = null;
		}).ConfigureAwait(false);

	/// <inheritdoc />
	public bool TryWrite(TEvent item)
	{
		EnsureStarted();
		BeforeWrite();
		StampDocument(item);
		if (_strategy == IngestSyncStrategy.Multiplex)
			return _primaryChannel!.TryWrite(item) && _secondaryChannel!.TryWrite(item);
		return _primaryChannel!.TryWrite(item);
	}

	/// <inheritdoc />
	public Task<bool> WaitToWriteAsync(TEvent item, CancellationToken ctx = default)
	{
		EnsureStarted();
		BeforeWrite();
		StampDocument(item);
		if (_strategy == IngestSyncStrategy.Multiplex)
			return WaitToWriteBothAsync(item, ctx);
		return _primaryChannel!.WaitToWriteAsync(item, ctx);
	}

	/// <inheritdoc />
	public bool TryWriteMany(IEnumerable<TEvent> events)
	{
		EnsureStarted();
		BeforeWrite();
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
		BeforeWrite();
		var allWritten = true;
		foreach (var e in events)
		{
			if (!await WaitToWriteAsync(e, ctx).ConfigureAwait(false))
				allWritten = false;
		}
		return allWritten;
	}

	/// <summary>
	/// Drains both channels, then runs the completion of the run, its extra steps and the post-complete hook.
	/// <para>Returns <c>false</c> without changing anything when a channel did not drain within <paramref name="drainMaxWait"/>:
	/// deleting old documents or switching aliases is only right when every document of the run reached Elasticsearch.</para>
	/// </summary>
	public async Task<bool> CompleteAsync(TimeSpan? drainMaxWait = null, CancellationToken ctx = default) =>
		await _lifecycle.CompleteAsync(GetType().Name, _journal, () => CompleteCoreAsync(drainMaxWait, ctx)).ConfigureAwait(false);

	/// <inheritdoc />
	public void Dispose()
	{
		_lifecycle.MarkDisposed();
		_primaryChannel?.Dispose();
		_secondaryChannel?.Dispose();
		GC.SuppressFinalize(this);
	}

	protected async Task<bool> WaitToWriteBothAsync(TEvent item, CancellationToken ctx)
	{
		var primary = await _primaryChannel!.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
		var secondary = await _secondaryChannel!.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
		return primary && secondary;
	}

	protected Task RunStepsAsync(IReadOnlyList<IIngestStep> steps, CompletionJournal? journal, CancellationToken ctx) =>
		WorkflowSteps.RunAsync(steps, IsDelta, _transport, _primaryChannel!.Options.BufferOptions.TimeProvider, Provide, journal, ctx);

	/// <summary>What the steps of the workflow can read.</summary>
	private void Provide(IngestContext context)
	{
		context.Set(WorkflowKeys.Strategy, _strategy);
		context.Set(WorkflowKeys.BatchTimestamp, _batchTimestamp);
		context.Set(WorkflowKeys.PrimaryWriteAlias, _primaryWriteAlias!);
		context.Set(WorkflowKeys.SecondaryWriteAlias, _secondaryWriteAlias!);
		context.Set(WorkflowKeys.PrimaryReadAlias, _primaryTypeContext.ResolveReadTarget());
		context.Set(WorkflowKeys.SecondaryReadAlias, _secondaryTypeContext.ResolveReadTarget());
		ProvideMore(context);
	}

	protected void EnsureStarted() => _lifecycle.EnsureStarted();
}
