// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Bulk;

/// <summary>Options for <c>IngestAllAsync</c> on a <see cref="BulkSender{TItem,TBody}"/>.</summary>
public sealed record IngestAllOptions
{
	/// <summary>The number of items per <c>_bulk</c> request. Defaults to 1,000.</summary>
	public int BatchSize { get; init; } = 1_000;

	/// <summary>The maximum number of requests in flight, <c>1</c> sends batches strictly in order. Defaults to 128, the same ceiling as a channel: a request waits for the server, so the processor count says nothing about how many are useful.</summary>
	public int MaxConcurrency { get; init; } = DefaultMaxConcurrency;

	internal const int DefaultMaxConcurrency = 128;

	/// <summary>Overrides the retry policy of the sender for this call.</summary>
	public BulkRetryPolicy? Retry { get; init; }

	/// <summary>
	/// Called after every batch settled, one call at a time, never concurrently. A callback that throws ends the call with that exception.
	/// </summary>
	public Action<IngestProgress>? OnProgress { get; init; }

	/// <summary>
	/// Called after a batch settled with the items of that batch that were not persisted (position and final response), one call at a time.
	/// A huge source need not keep its failures in <see cref="BulkIngestAllResult.Failures"/>: take them here. Not called for a batch without failures.
	/// </summary>
	public Action<IReadOnlyList<BulkIngestFailure>>? OnRejected { get; init; }

	/// <summary>
	/// The most failures <see cref="BulkIngestAllResult.Failures"/> keeps (the first to settle); the count of all of them is
	/// <see cref="IngestAllResult.RetriesExhausted"/>. Defaults to 1,000.
	/// </summary>
	public int MaxRecordedFailures { get; init; } = 1_000;
}

/// <summary>An item that was not persisted.</summary>
/// <param name="Position">The zero based position of the item in the source sequence.</param>
/// <param name="Item">The final response for the item.</param>
public readonly record struct BulkIngestFailure(long Position, BulkResponseItem Item);

/// <summary>One update of <c>IngestAllProgressAsync</c>: where the run is and the failures that came with it.</summary>
/// <param name="Progress">Where the run is after the batch that settled. In the last update, the end state.</param>
/// <param name="Failures">The items of that batch that were not persisted, with their position in the source. Empty in the last update: each failure came with its batch.</param>
public readonly record struct BulkIngestUpdate(IngestProgress Progress, IReadOnlyList<BulkIngestFailure> Failures);

/// <summary>The outcome of <c>IngestAllAsync</c> on a <see cref="BulkSender{TItem,TBody}"/>.</summary>
public sealed class BulkIngestAllResult : IngestAllResult
{
	internal BulkIngestAllResult(long read, long batches, IReadOnlyList<BulkIngestFailure> failures, long failed) : base(read, batches, failed) =>
		Failures = failures;

	/// <summary>
	/// The items that were still failing after retries, ordered by position, up to <see cref="IngestAllOptions.MaxRecordedFailures"/>
	/// (the first to settle). Empty when everything was persisted.
	/// </summary>
	public IReadOnlyList<BulkIngestFailure> Failures { get; }

	/// <summary>The number of items that were not persisted, also those <see cref="Failures"/> does not hold.</summary>
	public long Failed => RetriesExhausted;

	/// <summary><c>true</c> when more items failed than <see cref="Failures"/> holds.</summary>
	public bool FailuresTruncated => Failed > Failures.Count;

	/// <summary>The number of items that were persisted.</summary>
	public long Succeeded => Read - Failed;
}

public sealed partial class BulkSender<TItem, TBody>
{
	/// <summary>
	/// Pulls <paramref name="source"/> to exhaustion, sends it in batches and returns once every batch settled.
	/// Retries use the sender's <see cref="BulkRetryPolicy"/> unless <see cref="IngestAllOptions.Retry"/> overrides it.
	/// </summary>
	public async Task<BulkIngestAllResult> IngestAllAsync(IEnumerable<TItem> source, IngestAllOptions? options = null, CancellationToken ct = default)
	{
		var run = new IngestRun(this, options, ct);
		await run.Pump.RunAsync(source, ct).ConfigureAwait(false);
		return run.Result();
	}

	/// <inheritdoc cref="IngestAllAsync(IEnumerable{TItem},IngestAllOptions,CancellationToken)"/>
	public async Task<BulkIngestAllResult> IngestAllAsync(IAsyncEnumerable<TItem> source, IngestAllOptions? options = null, CancellationToken ct = default)
	{
		var run = new IngestRun(this, options, ct);
		await run.Pump.RunAsync(source, ct).ConfigureAwait(false);
		return run.Result();
	}

	/// <summary>
	/// <see cref="IngestAllAsync(IEnumerable{TItem},IngestAllOptions,CancellationToken)"/> as a stream: one <see cref="BulkIngestUpdate"/> after every
	/// batch settled, with the failures that batch left. The last update is the end state, with the counts of the
	/// <see cref="BulkIngestAllResult"/> the other method returns. <see cref="IngestAllOptions.OnProgress"/> and
	/// <see cref="IngestAllOptions.OnRejected"/> are still called. The run starts when enumeration starts; stopping enumeration, or cancelling
	/// <paramref name="ct"/>, cancels it; a fault is thrown once the updates before it have been read.
	/// </summary>
	public IAsyncEnumerable<BulkIngestUpdate> IngestAllProgressAsync(
		IEnumerable<TItem> source,
		IngestAllOptions? options = null,
		CancellationToken ct = default
	) => StreamAsync((o, c) => IngestAllAsync(source, o, c), options, ct);

	/// <inheritdoc cref="IngestAllProgressAsync(IEnumerable{TItem},IngestAllOptions,CancellationToken)"/>
	public IAsyncEnumerable<BulkIngestUpdate> IngestAllProgressAsync(
		IAsyncEnumerable<TItem> source,
		IngestAllOptions? options = null,
		CancellationToken ct = default
	) => StreamAsync((o, c) => IngestAllAsync(source, o, c), options, ct);

	private static IAsyncEnumerable<BulkIngestUpdate> StreamAsync(
		Func<IngestAllOptions, CancellationToken, Task<BulkIngestAllResult>> run,
		IngestAllOptions? options,
		CancellationToken ct
	) =>
		UpdateStream.RunAsync<BulkIngestUpdate>(
			async (report, token) =>
			{
				// a batch tells its failures, then its progress, from the same serialized callbacks: one update per batch carries both
				IReadOnlyList<BulkIngestFailure> pending = Array.Empty<BulkIngestFailure>();
				var o = (options ?? new IngestAllOptions()) with
				{
					OnRejected = f =>
					{
						options?.OnRejected?.Invoke(f);
						pending = f;
					},
					OnProgress = p =>
					{
						options?.OnProgress?.Invoke(p);
						var failures = pending;
						pending = Array.Empty<BulkIngestFailure>();
						report(new BulkIngestUpdate(p, failures));
					}
				};
				var r = await run(o, token).ConfigureAwait(false);
				return new BulkIngestUpdate(new IngestProgress(r.Read, r.Batches, r.Batches, r.Read, r.Failed), Array.Empty<BulkIngestFailure>());
			},
			ct
		);

	/// <summary>One <c>IngestAllAsync</c> call: the pump that batches and bounds, and the failures its batches left.</summary>
	private sealed class IngestRun
	{
		private readonly BulkSender<TItem, TBody> _sender;
		private readonly BulkRetryPolicy _retry;
		private readonly CancellationToken _ct;
		private readonly List<BulkIngestFailure> _failures = new();
		private readonly IngestAllOptions? _options;
		private readonly int _maxRecorded;
		private long _failed;

		public IngestRun(BulkSender<TItem, TBody> sender, IngestAllOptions? options, CancellationToken ct)
		{
			_sender = sender;
			_ct = ct;
			_options = options;
			_maxRecorded = Math.Max(0, options?.MaxRecordedFailures ?? 1_000);
			_retry = options?.Retry ?? sender._retry;
			var concurrency = Math.Max(1, options?.MaxConcurrency ?? IngestAllOptions.DefaultMaxConcurrency);
			Pump = new BatchPump<TItem, BulkResponse>(
				sender._itemPool,
				options?.BatchSize ?? 1_000,
				() => concurrency,
				sender._time,
				maxBatchAge: null,
				SendAsync,
				Settled,
				sliceArrays: true
			);
		}

		public BatchPump<TItem, BulkResponse> Pump { get; }

		// the span cannot live across an await, so the send starts here and the export awaits what it returned
		private Task<BulkResponse> StartSendAsync(PumpBatch<TItem> batch)
		{
			// serialization completes synchronously inside SendCore, so a rented array is free to go back right after
			try
			{
				return _sender.SendCoreAsync(new ReadOnlySpan<TItem>(batch.Items, batch.Offset, batch.Count), _retry, _ct);
			}
			finally
			{
				batch.Release();
			}
		}

		private async Task<BulkResponse> SendAsync(PumpBatch<TItem> batch)
		{
			_ct.ThrowIfCancellationRequested();
			// off the thread that reads the source: serializing the batch is synchronous, started inline it would happen on the reader, one batch after the other
			await Task.Yield();
			return await StartSendAsync(batch).ConfigureAwait(false);
		}

		// called one at a time by the pump, so the list needs no lock
		private void Settled(PumpBatch<TItem> batch, BulkResponse response)
		{
			var position = batch.Position;
			var length = batch.Count;
			List<BulkIngestFailure>? rejected = null;
			if (response.ApiCallDetails.HasSuccessfulStatusCode && response.Items is { } items && items.Count == length)
			{
				var i = 0;
				foreach (var item in items)
				{
					if (item.Status is < 200 or > 299)
						(rejected ??= []).Add(new BulkIngestFailure(position + i, item));
					i++;
				}
			}
			else
			{
				// the request itself failed, every item of the batch is lost
				var status = response.ApiCallDetails.HttpStatusCode ?? 0;
				rejected = new List<BulkIngestFailure>(length);
				for (var i = 0; i < length; i++)
					rejected.Add(new BulkIngestFailure(
						position + i,
						new BulkResponseItem
						{
							Action = "index",
							Status = status
						}
					));
			}

			if (rejected is not null)
			{
				_failed += rejected.Count;
				var room = _maxRecorded - _failures.Count;
				if (room > 0)
					_failures.AddRange(room >= rejected.Count ? rejected : rejected.GetRange(0, room));
				_options?.OnRejected?.Invoke(rejected);
			}
			_options?.OnProgress?.Invoke(new IngestProgress(Pump.Read, Pump.Batches, Pump.BatchesSettled, Pump.ItemsSettled, _failed));
		}

		public BulkIngestAllResult Result() => new(Pump.Read, Pump.Batches, _failures.OrderBy(f => f.Position).ToArray(), _failed);
	}
}

public static partial class BulkSender
{
	/// <summary>
	/// The one-off helper: stores <paramref name="items"/> in <paramref name="target"/> and returns when every batch settled.
	/// Retries 429/502/503/504 per item unless <see cref="IngestAllOptions.Retry"/> says otherwise.
	/// </summary>
	/// <param name="transport">The transport to send over.</param>
	/// <param name="typeInfo">Serialization metadata for <typeparamref name="T"/>, use a source generated context for AOT.</param>
	/// <param name="items">The documents to store.</param>
	/// <param name="target">The index or data stream, optional when <paramref name="action"/> sets an index per item.</param>
	/// <param name="action">Decides the action per item, defaults to <see cref="BulkAction.Index"/> with a server generated id.</param>
	/// <param name="options">Batch size, concurrency and retry.</param>
	/// <param name="ct">Cancels the operation.</param>
	public static Task<BulkIngestAllResult> IngestAllAsync<T>(
		ITransport transport,
		JsonTypeInfo<T> typeInfo,
		IEnumerable<T> items,
		string? target = null,
		Func<T, BulkAction>? action = null,
		IngestAllOptions? options = null,
		CancellationToken ct = default
	) =>
		Create(transport, typeInfo, action ?? (static _ => BulkAction.Index()), target, options?.Retry ?? BulkRetryPolicy.Default).IngestAllAsync(
			items,
			options,
			ct
		);

	/// <inheritdoc cref="IngestAllAsync{T}(ITransport,JsonTypeInfo{T},IEnumerable{T},string,Func{T,BulkAction},IngestAllOptions,CancellationToken)"/>
	public static Task<BulkIngestAllResult> IngestAllAsync<T>(
		ITransport transport,
		JsonTypeInfo<T> typeInfo,
		IAsyncEnumerable<T> items,
		string? target = null,
		Func<T, BulkAction>? action = null,
		IngestAllOptions? options = null,
		CancellationToken ct = default
	) =>
		Create(transport, typeInfo, action ?? (static _ => BulkAction.Index()), target, options?.Retry ?? BulkRetryPolicy.Default).IngestAllAsync(
			items,
			options,
			ct
		);
}
