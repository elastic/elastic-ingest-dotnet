// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Buffers;
using Elastic.Channels.Spool;

#pragma warning disable VSTHRD003 // the tasks awaited here are started by this channel, and its own thread-pool tasks cannot deadlock on a context

namespace Elastic.Channels;

// The part of a channel that works with a spool, see docs/architecture/disk-spool.md. A channel without a spool never touches it.
public abstract partial class BufferedChannelBase<TChannelOptions, TEvent, TResponse>
{
	private IChannelSpool? _spool;
	private Task? _spoolTask;
	private readonly TaskCompletionSource<bool> _recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
	// records that are in the spool and have not reached an end: what a crash would not lose
	private long _persistedItems;
	// the spool failed: batches are exported from memory only from then on
	private volatile bool _spoolFaulted;
	// the writer was completed: a channel that is still recovering its spool finishes the completion when it is done
	private volatile bool _completeRequested;
	// exports of batches the spool did not take, started by the inbound loop, which is the only one to touch the list
	private readonly List<Task> _directExports = [];

	/// <summary>
	/// Whether the channel can write an event as a record and export records. A channel that does not cannot be given a
	/// <see cref="Channels.BufferOptions.Spool"/>: it throws when it is created, it never ignores the option.
	/// <para>Read while the channel is constructed: return a constant.</para>
	/// </summary>
	protected virtual bool SupportsRecords => false;

	/// <summary>
	/// Writes <paramref name="item"/> as a record: the bytes that go on the wire. Called once for each event of a batch, in order, and the
	/// bytes of one record follow those of the one before.
	/// </summary>
	protected virtual void WriteRecord(TEvent item, IBufferWriter<byte> writer) =>
		throw new NotSupportedException($"{GetType().Name} does not support records.");

	/// <summary>
	/// Where the records written now are sent, for example the bulk path and query. A spool keeps it with them, and a batch that waited across a
	/// restart is exported to it as <see cref="RecordBatch.Target"/>, not to what the channel is configured with by then. <c>null</c> when
	/// there is nothing to keep.
	/// </summary>
	protected virtual string? RecordTarget => null;

	/// <summary>
	/// Sends a batch of records once and returns what the destination answered. It must not return <c>null</c>.
	/// <para>The body of the batch can be several slices: send them in order and do not join them.</para>
	/// </summary>
	protected virtual Task<TResponse> ExportRecordsAsync(RecordBatch batch, CancellationToken ctx = default) =>
		throw new NotSupportedException($"{GetType().Name} does not support records.");

	/// <summary>
	/// Says what the <paramref name="response"/> meant for each record of <paramref name="batch"/>: <see cref="RecordResult.Done"/> (the default
	/// for a record the destination took), <see cref="RecordResult.Retry"/> or <see cref="RecordResult.Reject"/>. A record left without an
	/// outcome is sent again.
	/// </summary>
	protected virtual void ClassifyRecords(TResponse response, RecordBatch batch, Span<RecordResult> results) =>
		throw new NotSupportedException($"{GetType().Name} does not support records.");

	/// <summary>
	/// Whether <paramref name="response"/> says the request failed as a whole (no answer, or a 429 or a 5xx for the request) and
	/// so says nothing about the records in it. A spool uses it to stop leasing batches while the destination is down.
	/// </summary>
	protected virtual bool IsRequestFailure(TResponse response) => false;

	private void InitializeSpool()
	{
		_spool = BufferOptions.Spool;
		if (_spool is null)
		{
			_recovered.TrySetResult(true);
			return;
		}
		if (!SupportsRecords)
			throw new InvalidOperationException(
				$"{GetType().Name} was given a spool and does not support records. Use a channel that does (every channel of Elastic.Ingest.Elasticsearch does), or leave BufferOptions.Spool unset."
			);
		_ = RecoverSpoolAsync();
	}

	// A backlog that was left in the spool is exported without a write: the loops start as soon as there is one.
	private async Task RecoverSpoolAsync()
	{
		// the rest of the constructors of a derived channel runs before the first export of a backlog
		await Task.Yield();
		try
		{
			var recovery = await _spool!.RecoverAsync(TokenSource.Token).ConfigureAwait(false);
			if (recovery.Records > 0)
			{
				HoldPending(recovery.Records);
				Interlocked.Add(ref _persistedItems, recovery.Records);
			}
			_recovered.TrySetResult(true);
			if (recovery.Records > 0)
				EnsureStarted();
			CompleteAfterRecovery();
		}
		catch (Exception e)
		{
			// a spool that cannot open is not a reason to lose the events of this run: they are exported from memory, as without a spool
			_spoolFaulted = true;
			_recovered.TrySetResult(true);
			TryReport(e);
			CompleteAfterRecovery();
		}
		SettleDrain();
	}

	// TryComplete that came in while the spool recovered: the same transition it would have made, now that the loops had their chance to start
	private void CompleteAfterRecovery()
	{
		if (_completeRequested)
			_ = TryTransition(ChannelPhase.Running, ChannelPhase.Completing) || TryTransition(ChannelPhase.NotStarted, ChannelPhase.Completing);
	}

	// disposing the channel: what was appended is made durable, and the spool is closed
	private void CloseSpool()
	{
		if (_spool is not { } spool)
			return;
		try
		{
#pragma warning disable VSTHRD002 // Dispose is synchronous, and the flush runs on no context
			spool.FlushAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
		}
		catch (Exception e)
		{
			TryReport(e);
		}
		try
		{
			spool.Dispose();
		}
		catch (Exception e)
		{
			TryReport(e);
		}
	}

	private void TryReport(Exception e)
	{
		try
		{
			_callbacks.ExportExceptionCallback?.Invoke(e);
		}
		catch
		{
			// a callback that throws must not take down a thread of the channel
		}
	}

	// the inbound loop: a batch is serialized once, appended to the spool, and from there leased to an export
	private async Task FlushToSpoolAsync()
	{
		var outbound = new OutboundBuffer<TEvent>(InboundBuffer);
		var items = outbound.GetArraySegment();
		var count = items.Count;
		try
		{
			await _recovered.Task.ConfigureAwait(false);

			RecordBatch batch;
			try
			{
				batch = WriteBatch(items);
			}
			catch (Exception e)
			{
				// an event that cannot be written is not retried: it would fail the same way again
				TryReport(e);
				GiveUp(items);
				return;
			}

			var result = SpoolAppend.NotDurable;
			if (!_spoolFaulted)
			{
				try
				{
					result = await _spool!.AppendAsync(batch, TokenSource.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (TokenSource.IsCancellationRequested)
				{
					// the channel is going away and the batch was not appended: its items are abandoned
					batch.Dispose();
					return;
				}
				catch (Exception e)
				{
					_spoolFaulted = true;
					TryReport(e);
				}
			}

			if (result == SpoolAppend.Appended)
			{
				Interlocked.Add(ref _persistedItems, count);
				_callbacks.PublishToOutboundChannelCallback?.Invoke();
				return;
			}

			// not durable: the same export as a leased batch, without a lease
			await _gate.EnterAsync().ConfigureAwait(false);
			_directExports.RemoveAll(static task => task.IsCompleted);
			_directExports.Add(ExportRecordsOnThreadPoolAsync(batch, null));
			_callbacks.PublishToOutboundChannelCallback?.Invoke();
		}
		finally
		{
			outbound.Dispose();
		}
	}

	private RecordBatch WriteBatch(ArraySegment<TEvent> items)
	{
		var writer = new PooledBufferWriter(items.Count * 256);
		try
		{
			var ends = new int[items.Count];
			var events = new object[items.Count];
			for (var i = 0; i < items.Count; i++)
			{
				var @event = items.Array![items.Offset + i];
				WriteRecord(@event, writer);
				ends[i] = writer.WrittenCount;
				events[i] = @event;
			}
			return new RecordBatch(new ReadOnlySequence<byte>(writer.WrittenMemory), ends, events, writer)
			{
				Target = RecordTarget
			};
		}
		catch
		{
			writer.Dispose();
			throw;
		}
	}

	// events that could not be turned into records end as exhausted: they are reported, and not kept
	private void GiveUp(ArraySegment<TEvent> items)
	{
		_callbacks.ExportMaxRetriesCallback?.Invoke(items);
		_metrics?.Ended(0, items.Count, 0);
		ReleasePending(items.Count);
	}

	// the loop that leases batches from the spool: the counterpart of ConsumeOutboundEventsAsync, with the same gate
	private async Task ConsumeSpoolAsync()
	{
		var tasks = new List<Task>(MaxConcurrency * 2);
		try
		{
			await _recovered.Task.ConfigureAwait(false);
			while (!_spoolFaulted)
			{
				// The lease comes first: an export that sleeps its backoff gives up its place in the gate and takes it again, and a loop
				// that held a place while it waits for a batch could keep it from doing so.
				var lease = await _spool!.LeaseAsync(TokenSource.Token).ConfigureAwait(false);
				if (lease is null)
					break;
				await _gate.EnterAsync().ConfigureAwait(false);
				tasks.RemoveAll(static task => task.IsCompleted);
				tasks.Add(ExportRecordsOnThreadPoolAsync(lease.Batch, lease));
			}
		}
		catch (OperationCanceledException)
		{
			// the channel was cancelled: what is leased is released when its export ends
		}
		catch (Exception e)
		{
			_spoolFaulted = true;
			TryReport(e);
		}
		await Task.WhenAll(tasks).ConfigureAwait(false);
	}

	private async Task<int> ExportRecordsOnThreadPoolAsync(RecordBatch batch, SpoolLease? lease)
	{
		try
		{
			await Task.Yield();
			var export = new RecordExport(this, batch, lease);
			return await ExportBatchAsync(batch, new RecordOutboundBuffer(batch), new RecordBatchOps(export), TokenSource.Token).ConfigureAwait(false);
		}
		finally
		{
			_gate.Exit();
		}
	}

	// The buffer of an export of records: the memory is the spool's, or the export's when the batch was not appended.
	private sealed class RecordOutboundBuffer(RecordBatch batch) : IOutboundBuffer<TEvent>
	{
		public int Count => batch.Count;

		public TimeSpan? DurationSinceFirstWrite => null;

		public long EstimatedBytes => batch.Body.Length;

		public ArraySegment<TEvent> GetArraySegment() => EmptyArraySegments<TEvent>.Empty;

		public void Dispose()
		{ }
	}

	/// <summary>What became of each record of a batch while it is exported, kept across the attempts that send fewer and fewer of them.</summary>
	private sealed class RecordExport(BufferedChannelBase<TChannelOptions, TEvent, TResponse> channel, RecordBatch original, SpoolLease? lease)
	{
		public BufferedChannelBase<TChannelOptions, TEvent, TResponse> Channel { get; } = channel;

		public RecordBatch Original { get; } = original;

		public SpoolLease? Lease { get; } = lease;

		// where each record of the batch that is being sent is in the original batch
		public int[] Map { get; set; } = Enumerable.Range(0, original.Count).ToArray();

		// the end of each record of the original batch, Pending until it has one
		public RecordResult[] Final { get; } = new RecordResult[original.Count];

		public bool RequestFailed { get; set; }

		// the export was stopped by the channel: nothing is known about the records, and they stay in the spool
		public bool Cancelled { get; set; }

		public bool Unresolved => Final.Any(static r => r.Outcome == RecordOutcome.Pending);

		public IReadOnlyCollection<TEvent>? EventsOf(RecordBatch batch) => batch.Events?.Cast<TEvent>().ToArray();
	}

	private readonly struct RecordBatchOps(RecordExport export) : IBatchOps<RecordBatch>
	{
		private static readonly RecordBatch NoRecords = new(ReadOnlySequence<byte>.Empty, [], []);

		public RecordBatch None => NoRecords;

		public int Count(RecordBatch batch) => batch.Count;

		public async Task<TResponse> ExportAsync(RecordBatch batch, CancellationToken ct)
		{
			try
			{
				var response = await export.Channel.ExportRecordsAsync(batch, ct).ConfigureAwait(false);
				export.RequestFailed = response is null || export.Channel.IsRequestFailure(response);
				return response!;
			}
			catch (Exception e)
			{
				export.RequestFailed = true;
				export.Cancelled = e is OperationCanceledException && ct.IsCancellationRequested;
				throw;
			}
		}

		public RecordBatch Retry(TResponse response, RecordBatch batch, IWriteTrackingBuffer statistics)
		{
			var results = new RecordResult[batch.Count];
			export.Channel.ClassifyRecords(response, batch, results);
			var keep = new bool[batch.Count];
			var map = new List<int>();
			for (var i = 0; i < results.Length; i++)
			{
				var outcome = results[i].Outcome;
				// a record without an outcome was not understood: it is sent again, and not lost
				if (outcome is RecordOutcome.Pending or RecordOutcome.Retry)
				{
					keep[i] = true;
					map.Add(export.Map[i]);
				}
				else
					export.Final[export.Map[i]] = results[i];
			}
			export.Map = map.ToArray();
			return batch.Select(keep);
		}

		public void Exhausted(RecordBatch batch)
		{
			// an export that was cut short did not give up on its records: they are exported again
			if (export.Cancelled)
				return;
			// A request that failed as a whole says the destination is down, and nothing about its records: they stay in the spool, and
			// the spool's circuit decides when they are tried again. Only a record the server answered for can run out of retries.
			if (export.RequestFailed)
				return;
			foreach (var index in export.Map)
				export.Final[index] = new RecordResult(RecordOutcome.Exhausted);
			if (export.EventsOf(batch) is { } events)
				export.Channel._callbacks.ExportMaxRetriesCallback?.Invoke(events);
		}

		public void Retrying(RecordBatch batch)
		{
			if (export.EventsOf(batch) is { } events)
				export.Channel._callbacks.ExportRetryCallback?.Invoke(events);
		}

		public int MaxRetries(int configured) => export.Lease?.MaxAttempts is { } attempts ? Math.Max(0, attempts - 1) : configured;

		public int Ended(RecordBatch remaining, int exhausted, int itemsInBuffer)
		{
			var channel = export.Channel;
			var lease = export.Lease;
			if (lease is null)
			{
				// a batch that was not appended is only in memory: whatever happened to it is the end of it
				export.Original.Dispose();
				return itemsInBuffer;
			}
			try
			{
				if (export.Unresolved)
				{
					// cut short: the batch stays in the spool and is exported again, so its items are still pending
					channel._spool!.Release(lease, export.RequestFailed);
					return 0;
				}
				channel._spool!.Complete(lease, export.Final, export.RequestFailed);
			}
			catch (Exception e)
			{
				// the batch stays in the spool, which at least once delivery allows
				channel.TryReport(e);
			}
			finally
			{
				// the memory of a leased batch, which the spool read for this export, goes back to where it came from
				lease.Batch.Dispose();
			}
			Interlocked.Add(ref channel._persistedItems, -itemsInBuffer);
			return itemsInBuffer;
		}
	}
}
