// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>The outcome of <see cref="SyncOrchestratorExtensions.IngestAllAsync{TEvent}(ISyncOrchestrator{TEvent},IEnumerable{TEvent},BootstrapMethod,TimeSpan?,CancellationToken)"/>.</summary>
public sealed class OrchestratedIngestResult
{
	internal OrchestratedIngestResult(long read, bool completed, ISyncOrchestratorContext context)
	{
		Read = read;
		Completed = completed;
		Context = context;
	}

	/// <summary>The documents read from the source and accepted by the orchestrator.</summary>
	public long Read { get; }

	/// <summary>
	/// The result of <see cref="ISyncOrchestrator{TEvent}.CompleteAsync"/>: <c>true</c> when every channel drained and the aliases moved,
	/// <c>false</c> when a channel did not drain in time and nothing was changed.
	/// </summary>
	public bool Completed { get; }

	/// <summary>What <see cref="ISyncOrchestrator{TEvent}.StartAsync"/> resolved.</summary>
	public ISyncOrchestratorContext Context { get; }
}

/// <summary>Loading a finite source through a sync orchestrator.</summary>
public static class SyncOrchestratorExtensions
{
	/// <summary>
	/// Starts the orchestrator, writes every document of <paramref name="source"/> (waiting for room, so the source is read no faster than the
	/// channels take it), then completes it: drain, secondary propagation, alias updates.
	/// <para>Nothing is completed when the call fails or is cancelled while reading: the aliases stay where they were and the orchestrator
	/// is left as it is, for the caller to dispose. The orchestrator must not be started already, and it is final after a completed run.</para>
	/// </summary>
	/// <param name="orchestrator">A new orchestrator.</param>
	/// <param name="source">The documents.</param>
	/// <param name="method">How the target is bootstrapped.</param>
	/// <param name="drainMaxWait">How long each channel gets to drain, see <see cref="ISyncOrchestrator{TEvent}.CompleteAsync"/>.</param>
	/// <param name="ctx">Cancels the reading, the writes and the completion.</param>
	/// <exception cref="InvalidOperationException">The orchestrator stopped accepting documents while the source was read.</exception>
	public static async Task<OrchestratedIngestResult> IngestAllAsync<TEvent>(
		this ISyncOrchestrator<TEvent> orchestrator,
		IEnumerable<TEvent> source,
		BootstrapMethod method,
		TimeSpan? drainMaxWait = null,
		CancellationToken ctx = default
	) where TEvent : class
	{
		var context = await orchestrator.StartAsync(method, ctx).ConfigureAwait(false);
		long read = 0;
		foreach (var document in source)
		{
			await WriteAsync(orchestrator, document, ctx).ConfigureAwait(false);
			read++;
		}
		var completed = await orchestrator.CompleteAsync(drainMaxWait, ctx).ConfigureAwait(false);
		return new OrchestratedIngestResult(read, completed, context);
	}

	/// <inheritdoc cref="IngestAllAsync{TEvent}(ISyncOrchestrator{TEvent},IEnumerable{TEvent},BootstrapMethod,TimeSpan?,CancellationToken)"/>
	public static async Task<OrchestratedIngestResult> IngestAllAsync<TEvent>(
		this ISyncOrchestrator<TEvent> orchestrator,
		IAsyncEnumerable<TEvent> source,
		BootstrapMethod method,
		TimeSpan? drainMaxWait = null,
		CancellationToken ctx = default
	) where TEvent : class
	{
		var context = await orchestrator.StartAsync(method, ctx).ConfigureAwait(false);
		long read = 0;
		await foreach (var document in source.WithCancellation(ctx).ConfigureAwait(false))
		{
			await WriteAsync(orchestrator, document, ctx).ConfigureAwait(false);
			read++;
		}
		var completed = await orchestrator.CompleteAsync(drainMaxWait, ctx).ConfigureAwait(false);
		return new OrchestratedIngestResult(read, completed, context);
	}

	private static async Task WriteAsync<TEvent>(ISyncOrchestrator<TEvent> orchestrator, TEvent document, CancellationToken ctx) where TEvent : class
	{
		if (!await orchestrator.WaitToWriteAsync(document, ctx).ConfigureAwait(false))
			throw new InvalidOperationException("The orchestrator stopped accepting documents while the source was read, nothing was completed.");
	}
}
