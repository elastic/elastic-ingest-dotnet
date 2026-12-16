// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

public sealed partial class DiskSpool
{
	/// <summary>
	/// The next batch that was not exported, in the order it was written. Waits for one, and for the circuit: after a number
	/// of failed requests in a row it waits, leaving the backlog on disk, and lets one batch through as a probe. Returns
	/// <c>null</c> when <see cref="CompleteAdding"/> was called and everything ended, or the spool is disposed.
	/// </summary>
	public ValueTask<SpoolLease?> LeaseAsync(CancellationToken ctx) => LeaseCoreAsync(wait: true, ctx);

	/// <summary>The next batch if one can be leased now, and <c>null</c> when none can, or when the spool is drained (see <see cref="IsDrained"/>).</summary>
	internal ValueTask<SpoolLease?> TryLeaseAsync(CancellationToken ctx) => LeaseCoreAsync(wait: false, ctx);

	/// <summary>Whether <see cref="CompleteAdding"/> was called and nothing is left to lease, or the spool is disposed.</summary>
	internal bool IsDrained
	{
		get
		{
			lock (_gate)
				return _disposed || (_addingComplete && _frames.Count == 0);
		}
	}

	private async ValueTask<SpoolLease?> LeaseCoreAsync(bool wait, CancellationToken ctx)
	{
		while (true)
		{
			ctx.ThrowIfCancellationRequested();
			Frame? frame = null;
			Frame? expired = null;
			RecordBatch? hot = null;
			var probe = false;
			TimeSpan? delay = null;
			Task changed;
			lock (_gate)
			{
				if (_disposed)
					return null;
				if (!_recovered)
					throw new InvalidOperationException("The spool is read before it recovered.");
				changed = _changed.Task;
				var next = NextAppended();
				if (next is not null && IsExpired(next))
				{
					// a batch that waited too long is not sent, and the circuit has nothing to say about it
					expired = next;
					next.State = FrameState.Leased;
					next = null;
				}
				if (next is null)
				{
					if (expired is null && _addingComplete && _frames.Count == 0)
						return null;
				}
				else
				{
					switch (_circuit.Next(Now))
					{
						case ReaderCircuit.Decision.Lease:
							frame = next;
							break;
						case ReaderCircuit.Decision.Probe:
							frame = next;
							probe = true;
							break;
						case ReaderCircuit.Decision.Wait:
							delay = _circuit.OpenUntil - Now;
							// the backlog still ages while the circuit is open: the wait ends when the next batch expires, which is the only timer the spool arms for it
							if (_options.MaxAge is { } age)
							{
								var untilExpiry = TimeSpan.FromTicks(Math.Max(1, next.Ticks + age.Ticks - Now.UtcTicks + 1));
								if (untilExpiry < delay)
									delay = untilExpiry;
							}
							break;
					}
					if (frame is not null)
					{
						frame.State = FrameState.Leased;
						_circuit.Leased(probe);
						if (frame.Hot is { } kept)
						{
							// still in memory as it was written: it is exported from there, and the lease owns it from now on
							hot = kept;
							frame.Hot = null;
							_hotBytes -= kept.Body.Length;
						}
					}
				}
			}
			if (expired is not null)
			{
				// when the letters are not safe the batch stays, and is looked at again after a pause
				if (!ExpireFrame(expired))
				{
					if (!wait)
						return null;
					await WaitForAsync(changed, TimeSpan.FromSeconds(1), ctx).ConfigureAwait(false);
				}
				continue;
			}
			if (frame is null)
			{
				if (!wait)
					return null;
				await WaitForAsync(changed, delay, ctx).ConfigureAwait(false);
				continue;
			}

			var batch = hot ?? ReadFrame(frame);
			if (batch is null)
			{
				// what is on disk is not what was written: it is skipped, and counted
				lock (_gate)
				{
					_stats.CorruptBatches++;
					EndFrame(frame);
					_circuit.Released(probe, false, Now);
				}
				Signal();
				continue;
			}
			lock (_gate)
				batch.Target = _segments.TryGetValue(frame.Start.Segment, out var home) && home.Target.Length > 0 ? home.Target : null;
			return new SpoolLease(batch, probe, probe ? 1 : null);
		}
	}

	/// <summary>The next batch if there is one, without waiting and without the circuit. For the dead letter queue.</summary>
	internal SpoolLease? LeaseNow()
	{
		while (true)
		{
			Frame? frame;
			lock (_gate)
			{
				if (_disposed || !_recovered)
					return null;
				frame = NextAppended();
				if (frame is null)
					return null;
				frame.State = FrameState.Leased;
			}
			var batch = ReadFrame(frame);
			if (batch is not null)
				return new SpoolLease(batch);
			lock (_gate)
			{
				_stats.CorruptBatches++;
				EndFrame(frame);
			}
			Signal();
		}
	}

	private bool IsExpired(Frame frame) => _options.MaxAge is { } age && Now.UtcTicks - frame.Ticks > age.Ticks;

	/// <summary>Ends a batch that is older than <see cref="DiskSpoolOptions.MaxAge"/> without sending it. <c>false</c> when its letters could not be kept: it is not ended then.</summary>
	private bool ExpireFrame(Frame frame)
	{
		lock (_gate)
			DropHot(frame);
		var batch = ReadFrame(frame);
		lock (_gate)
		{
			if (batch is null)
				_stats.CorruptBatches++;
			else
			{
				try
				{
					if (_deadLetterSpool is not null && (_options.DeadLetterOn & DeadLetterReason.Expired) != 0)
					{
						var letters = new List<byte[]>(batch.Count);
						for (var i = 0; i < batch.Count; i++)
							letters.Add(
								DeadLetterStore.Encode(
									DeadLetterReason.Expired,
									0,
									default,
									BuffersExtensions.ToArray(batch.Record(i)),
									frame.Start,
									Now.UtcTicks
								)
							);
						if (_deadLetterSpool.AppendNow(DeadLetterStore.Batch(letters)) != SpoolAppend.Appended)
						{
							_stats.WriteFailures++;
							frame.State = FrameState.Appended;
							return false;
						}
						_stats.DeadLetteredRecords += letters.Count;
					}
					_stats.ExpiredRecords += batch.Count;
				}
				finally
				{
					batch.Dispose();
				}
			}
			EndFrame(frame);
		}
		Signal();
		return true;
	}

	private Frame? NextAppended()
	{
		for (var node = _frames.First; node is not null; node = node.Next)
			if (node.Value.State == FrameState.Appended)
				return node.Value;
		return null;
	}

	// A read that fails its checks is made once more before the batch is declared corrupt: what is on disk is checksummed, and
	// a read that raced a write, or a device that hiccuped, must not end a batch for good.
	private RecordBatch? ReadFrame(Frame frame) => ReadFrameOnce(frame) ?? ReadFrameOnce(frame);

	private RecordBatch? ReadFrameOnce(Frame frame)
	{
		var segmentPath = SegmentPath(frame.Start.Segment);
		byte[]? buffer = null;
		try
		{
			using var stream = _fs.File.Open(segmentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			stream.Position = frame.Start.Offset;
			var length = frame.Length;
			buffer = ArrayPool<byte>.Shared.Rent(length);
			var read = 0;
			while (read < length)
			{
				var n = stream.Read(buffer, read, length - read);
				if (n == 0)
					return Fail(buffer);
				read += n;
			}
			SpoolFormat.ReadPrefix(buffer, out var frameLength, out var count, out var checksum);
			if (frameLength != length || count != frame.Count)
				return Fail(buffer);
			var endsLength = 4 * frame.Count;
			var payloadStart = SpoolFormat.FramePrefixSize + endsLength;
			var payloadLength = length - payloadStart;
			if (SpoolFormat.Checksum(buffer.AsSpan(SpoolFormat.FramePrefixSize, endsLength), buffer.AsSpan(payloadStart, payloadLength)) != checksum)
				return Fail(buffer);
			var ends = new int[frame.Count];
			for (var i = 0; i < ends.Length; i++)
				ends[i] = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(SpoolFormat.FramePrefixSize + 4 * i));
			if (ends[ends.Length - 1] != payloadLength)
				return Fail(buffer);
			var owner = new PooledBytes(buffer);
			buffer = null;
			return new RecordBatch(new ReadOnlySequence<byte>(owner.Array, payloadStart, payloadLength), ends, null, owner)
			{
				Start = frame.Start,
				End = frame.End
			};
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			lock (_gate)
				_stats.WriteFailures++;
			if (buffer is not null)
				ArrayPool<byte>.Shared.Return(buffer);
			return null;
		}
	}

	private static RecordBatch? Fail(byte[] buffer)
	{
		ArrayPool<byte>.Shared.Return(buffer);
		return null;
	}

	private string SegmentPath(long sequence) =>
		_segments.TryGetValue(sequence, out var segment)
			? segment.Path
			: _fs.Path.Combine(_segmentsDirectory, sequence.ToString("D16", System.Globalization.CultureInfo.InvariantCulture) + ".seg");

	private sealed class PooledBytes(byte[] array) : IDisposable
	{
		private byte[]? _array = array;

		public byte[] Array => _array ?? throw new ObjectDisposedException(nameof(PooledBytes));

		public void Dispose()
		{
			var taken = Interlocked.Exchange(ref _array, null);
			if (taken is not null)
				ArrayPool<byte>.Shared.Return(taken);
		}
	}

	/// <summary>Every record of the batch reached an end. They are counted, handed to <see cref="DiskSpoolOptions.RecordEnded"/> when they did not arrive, and the commit cursor moves.</summary>
	public void Complete(SpoolLease lease, IReadOnlyList<RecordResult> results, bool requestFailed)
	{
		var batch = lease.Batch;
		if (results.Count != batch.Count)
			throw new InvalidOperationException("One result for every record.");
		for (var i = 0; i < results.Count; i++)
			if (results[i].Outcome is RecordOutcome.Pending or RecordOutcome.Retry)
				throw new InvalidOperationException($"A record of a completed lease has an end, not {results[i].Outcome}.");

		// A request that failed as a whole says nothing about its records, however many times it was tried: they are not over.
		if (requestFailed)
			for (var i = 0; i < results.Count; i++)
				if (results[i].Outcome == RecordOutcome.Exhausted)
				{
					Release(lease, true);
					return;
				}

		List<SpoolRecordEnd>? ended = null;
		var callback = _options.RecordEnded;
		if (callback is not null)
			for (var i = 0; i < results.Count; i++)
				if (results[i].Outcome is RecordOutcome.Reject or RecordOutcome.Exhausted)
					(ended ??= []).Add(
						new SpoolRecordEnd(results[i].Outcome, results[i].Status, results[i].Error.ToArray(), BuffersExtensions.ToArray(batch.Record(i)))
					);

		var failedToKeep = false;
		lock (_gate)
		{
			if (_disposed)
				return;
			var frame = LeasedFrame(lease);
			if (_deadLetterSpool is not null && !KeepDeadLetters(frame, lease, results))
			{
				// the letters are not safe: the batch is not over, and a disk that fails here counts against the circuit
				frame.State = FrameState.Appended;
				_circuit.Released(lease.IsProbe, true, Now);
				ended = null;
				failedToKeep = true;
			}
			else
				for (var i = 0; i < results.Count; i++)
				{
					switch (results[i].Outcome)
					{
						case RecordOutcome.Done:
							_stats.DoneRecords++;
							break;
						case RecordOutcome.Reject:
							_stats.RejectedRecords++;
							break;
						default:
							_stats.ExhaustedRecords++;
							break;
					}
				}
			if (!failedToKeep)
			{
				EndFrame(frame);
				_circuit.Completed(lease.IsProbe, requestFailed, Now);
			}
		}
		Signal();
		if (ended is not null)
			foreach (var end in ended)
				callback!(end);
	}

	/// <summary>The lease goes back: the batch is leased again, from disk, when the circuit allows it.</summary>
	public void Release(SpoolLease lease, bool requestFailed)
	{
		lock (_gate)
		{
			if (_disposed)
				return;
			var frame = LeasedFrame(lease);
			frame.State = FrameState.Appended;
			_circuit.Released(lease.IsProbe, requestFailed, Now);
		}
		Signal();
	}

	/// <summary>Writes the letters of the batch, synced, before the batch ends. <c>false</c> when the queue could not take them.</summary>
	private bool KeepDeadLetters(Frame frame, SpoolLease lease, IReadOnlyList<RecordResult> results)
	{
		List<byte[]>? letters = null;
		for (var i = 0; i < results.Count; i++)
		{
			var outcome = results[i].Outcome;
			var reason = outcome == RecordOutcome.Reject ? DeadLetterReason.Rejected : DeadLetterReason.Exhausted;
			if (outcome is not (RecordOutcome.Reject or RecordOutcome.Exhausted) || (_options.DeadLetterOn & reason) == 0)
				continue;
			var record = BuffersExtensions.ToArray(lease.Batch.Record(i));
			(letters ??= []).Add(DeadLetterStore.Encode(reason, results[i].Status, results[i].Error.Span, record, frame.Start, Now.UtcTicks));
		}
		if (letters is null)
			return true;
		if (_deadLetterSpool!.AppendNow(DeadLetterStore.Batch(letters)) != SpoolAppend.Appended)
		{
			_stats.WriteFailures++;
			return false;
		}
		_stats.DeadLetteredRecords += letters.Count;
		return true;
	}

	private Frame LeasedFrame(SpoolLease lease)
	{
		if (!_byPosition.TryGetValue(lease.Batch.Start, out var node) || node.Value.State != FrameState.Leased)
			throw new InvalidOperationException("A lease is ended once, and only a lease of this spool.");
		return node.Value;
	}

	/// <summary>Marks the frame ended, moves the commit cursor over every frame that ended at the front, and writes the checkpoint and reclaims segments when that is due.</summary>
	private void EndFrame(Frame frame)
	{
		frame.State = FrameState.Ended;
		while (_frames.First is { } first && first.Value.State == FrameState.Ended)
		{
			_frames.RemoveFirst();
			_byPosition.Remove(first.Value.Start);
			if (_segments.TryGetValue(first.Value.Start.Segment, out var segment))
				segment.Frames--;
		}
		try
		{
			WriteCheckpoint(force: false);
			Reclaim();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			_stats.WriteFailures++;
		}
	}

	private void TryReclaim()
	{
		try
		{
			Reclaim();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			_stats.WriteFailures++;
		}
	}

	/// <summary>
	/// Writes the commit cursor as the checkpoint, to the older of the two slots. At most once an interval unless it is forced,
	/// and only when the cursor moved.
	/// </summary>
	private void WriteCheckpoint(bool force)
	{
		var commit = CommitCursor();
		if (commit == _checkpointed)
			return;
		var now = Now.UtcTicks;
		if (!force && now - _lastCheckpointTicks < _options.CheckpointInterval.Ticks)
			return;

		var generation = _generation + 1;
		var slot = (int)(generation & 1);
		var bytes = new byte[SpoolFormat.CheckpointSlotSize];
		SpoolFormat.WriteCheckpoint(bytes, generation, commit.Segment, commit.Offset);
		using (var stream = _fs.File.Open(_checkpointPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
		{
			stream.Position = (long)slot * SpoolFormat.CheckpointSlotSize;
			stream.Write(bytes, 0, bytes.Length);
			stream.Flush();
			if (_options.Durability != SpoolDurability.OsBuffered && stream is FileSystemStream fss)
				fss.Flush(true);
		}
		_generation = generation;
		_checkpointed = commit;
		_lastCheckpointTicks = now;
	}

	/// <summary>
	/// Deletes the segments, oldest first, that are closed, have no frame left, and lie before the checkpoint that is on disk.
	/// A segment is never deleted before the checkpoint that passes it is durable: if the process dies in between, the next run
	/// finds a segment it does not need and deletes it.
	/// </summary>
	private void Reclaim()
	{
		while (true)
		{
			Segment? oldest = null;
			foreach (var segment in _segments.Values)
			{
				oldest = segment;
				break;
			}
			if (oldest is null || !oldest.Closed || oldest.Frames > 0)
				return;
			var end = new SpoolPosition(oldest.Sequence, oldest.Size);
			if (_checkpointed < end)
			{
				if (CommitCursor() < end)
					return;
				WriteCheckpoint(force: true);
				if (_checkpointed < end)
					return;
			}
			if (!TryDelete(oldest.Path))
				return;
			_segments.Remove(oldest.Sequence);
			oldest.Unit?.Dispose();
			oldest.Unit = null;
			SettleUnbudgeted();
		}
	}
}
