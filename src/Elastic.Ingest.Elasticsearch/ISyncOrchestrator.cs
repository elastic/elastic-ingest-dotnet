// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// Common context returned by <see cref="ISyncOrchestrator{TEvent}.StartAsync"/>.
/// Concrete orchestrators return a richer subtype; callers using the interface
/// receive this view.
/// </summary>
public interface ISyncOrchestratorContext
{
	/// <summary> The resolved ingest strategy (Reindex or Multiplex). </summary>
	IngestSyncStrategy Strategy { get; }

	/// <summary> The batch timestamp stamped on every document in this run. </summary>
	DateTimeOffset BatchTimestamp { get; }

	/// <summary> The resolved primary write alias. </summary>
	string PrimaryWriteAlias { get; }

	/// <summary> The resolved secondary write alias. </summary>
	string SecondaryWriteAlias { get; }

	/// <summary> The resolved primary read target (read alias or fallback to write alias). </summary>
	string PrimaryReadAlias { get; }

	/// <summary> The resolved secondary read target (read alias or fallback to write alias). </summary>
	string SecondaryReadAlias { get; }

	/// <summary> Rollover decision details for the primary index. </summary>
	IndexRolloverInfo? PrimaryRollover { get; }

	/// <summary> Rollover decision details for the secondary index. </summary>
	IndexRolloverInfo? SecondaryRollover { get; }
}

/// <summary>
/// Shared lifecycle interface for orchestrators that synchronise a document type
/// across a primary and secondary Elasticsearch index pair.
/// <para>
/// Callers that need to work with either <see cref="IncrementalSyncOrchestrator{TEvent}"/>
/// or <see cref="DeltaSyncOrchestrator{TEvent}"/> interchangeably should target this
/// interface. Orchestrator-specific setup (e.g.
/// <c>DeltaSyncOrchestrator.BackfillRolledOverIndicesAsync</c>) is performed against
/// the concrete type before handing off to code that targets this interface.
/// </para>
/// </summary>
public interface ISyncOrchestrator<TEvent> : IDisposable where TEvent : class
{
	/// <summary> Writes a document to the run, without waiting. Returns <c>false</c> when it was not accepted. </summary>
	bool TryWrite(TEvent item);

	/// <summary> Writes a document to the run, waiting while its buffers are full. </summary>
	Task<bool> WaitToWriteAsync(TEvent item, CancellationToken ctx = default);

	/// <summary> Writes the documents to the run, without waiting. Returns <c>false</c> when they were not all accepted. </summary>
	bool TryWriteMany(IEnumerable<TEvent> events);

	/// <summary> Writes the documents to the run, waiting while its buffers are full. </summary>
	Task<bool> WaitToWriteManyAsync(IEnumerable<TEvent> events, CancellationToken ctx = default);

	/// <summary>
	/// Creates channels, runs bootstrap, and resolves the ingest strategy.
	/// Must be called before <see cref="IBufferedChannel{TEvent}.TryWrite"/> or
	/// <see cref="CompleteAsync"/>.
	/// </summary>
	Task<ISyncOrchestratorContext> StartAsync(BootstrapMethod method, CancellationToken ctx = default);

	/// <summary>
	/// Drains buffered writes, propagates changes to the secondary index, and applies
	/// alias updates. The exact completion steps differ per implementation:
	/// <see cref="IncrementalSyncOrchestrator{TEvent}"/> reaps stale documents;
	/// <see cref="DeltaSyncOrchestrator{TEvent}"/> does not.
	/// <para>Returns <c>false</c> without changing anything when a channel did not drain within <paramref name="drainMaxWait"/>, and
	/// the call can be repeated. After it returned <c>true</c> the run is final: completing again throws
	/// <see cref="InvalidOperationException"/>, and completing a disposed orchestrator throws <see cref="ObjectDisposedException"/>.</para>
	/// </summary>
	/// <param name="drainMaxWait">How long each channel gets to drain, by default the time its pending documents should need.</param>
	/// <param name="ctx">Cancels the completion.</param>
	/// <exception cref="InvalidOperationException">The orchestrator was not started, its start failed, or a completion already succeeded or is running.</exception>
	/// <exception cref="ObjectDisposedException">The orchestrator was disposed.</exception>
	Task<bool> CompleteAsync(TimeSpan? drainMaxWait = null, CancellationToken ctx = default);

	/// <summary>
	/// Registers a task that runs before channel bootstrap (e.g. creating synonym sets).
	/// Returns <c>this</c> for chaining.
	/// </summary>
	ISyncOrchestrator<TEvent> AddPreBootstrapTask(Func<ITransport, CancellationToken, Task> task);

	/// <summary> The batch timestamp assigned when the orchestrator was created. </summary>
	DateTimeOffset BatchTimestamp { get; }

	/// <summary> The resolved ingest strategy after <see cref="StartAsync"/> completes. </summary>
	IngestSyncStrategy Strategy { get; }
}
