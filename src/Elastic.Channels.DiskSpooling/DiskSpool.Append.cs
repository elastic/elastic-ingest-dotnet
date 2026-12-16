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
	/// Writes the batch as one frame, in one write, and takes it over: the batch is disposed once it is appended. A batch that
	/// could not be written, because the directory is full or the disk failed, is not disposed and comes back as
	/// <see cref="SpoolAppend.NotDurable"/>.
	/// </summary>
	public async ValueTask<SpoolAppend> AppendAsync(RecordBatch batch, CancellationToken ctx)
	{
		if (batch.Count == 0)
		{
			batch.Dispose();
			return SpoolAppend.Appended;
		}
		var payloadLength = checked((int)batch.Body.Length);
		var frameLength = SpoolFormat.FrameLength(batch.Count, payloadLength);
		while (true)
		{
			ctx.ThrowIfCancellationRequested();
			Task waitFor;
			lock (_gate)
			{
				ThrowIfDisposed();
				if (!_recovered)
					throw new InvalidOperationException("The spool is appended to before it recovered.");
				if (_addingComplete)
					throw new InvalidOperationException("The spool does not take batches after CompleteAdding.");

				waitFor = _changed.Task;
				var outcome = TryAppend(batch, frameLength);
				if (outcome == AppendResult.Yes)
				{
					batch.Dispose();
					break;
				}
				if (outcome == AppendResult.NotDurable || _options.FullMode != SpoolFullMode.Wait)
				{
					_stats.NotDurableBatches++;
					_stats.NotDurableRecords += batch.Count;
					return SpoolAppend.NotDurable;
				}
			}
			await WaitForAsync(waitFor, null, ctx).ConfigureAwait(false);
		}
		Signal();
		return SpoolAppend.Appended;
	}

	/// <summary>Appends without waiting: a batch that does not fit is <see cref="SpoolAppend.NotDurable"/>. For the dead letter queue.</summary>
	internal SpoolAppend AppendNow(RecordBatch batch)
	{
		var frameLength = SpoolFormat.FrameLength(batch.Count, checked((int)batch.Body.Length));
		lock (_gate)
		{
			ThrowIfDisposed();
			if (!_recovered)
				throw new InvalidOperationException("The spool is appended to before it recovered.");
			if (TryAppend(batch, frameLength) != AppendResult.Yes)
			{
				_stats.NotDurableBatches++;
				_stats.NotDurableRecords += batch.Count;
				return SpoolAppend.NotDurable;
			}
			batch.Dispose();
		}
		Signal();
		return SpoolAppend.Appended;
	}

	private enum AppendResult
	{
		Yes,
		Full,
		NotDurable
	}

	private AppendResult TryAppend(RecordBatch batch, int frameLength)
	{
		if (SpoolFormat.HeaderSize + frameLength + 2L * SpoolFormat.CheckpointSlotSize > _mainMaxBytes)
			return AppendResult.NotDurable;
		try
		{
			if (!Reserve(frameLength))
				return AppendResult.Full;
			var segment = _active!;
			if (segment.Writer is null)
				OpenWriter(segment);
			WriteFrame(segment, batch, frameLength);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// what the writer holds may be half a frame: it is cut back to the size that was good when the writer opens again
			_stats.WriteFailures++;
			if (_active is { } active)
				CloseWriter(active);
			return AppendResult.NotDurable;
		}
		return AppendResult.Yes;
	}

	private void WriteFrame(Segment segment, RecordBatch batch, int frameLength)
	{
		var payloadLength = (int)batch.Body.Length;
		var endsLength = 4 * batch.Count;
		var buffer = ArrayPool<byte>.Shared.Rent(frameLength);
		try
		{
			var ends = buffer.AsSpan(SpoolFormat.FramePrefixSize, endsLength);
			var ranges = batch.Ends;
			for (var i = 0; i < ranges.Length; i++)
				BinaryPrimitives.WriteUInt32LittleEndian(ends.Slice(4 * i), (uint)ranges[i]);
			var payload = buffer.AsSpan(SpoolFormat.FramePrefixSize + endsLength, payloadLength);
			batch.Body.CopyTo(payload);
			var checksum = SpoolFormat.Checksum(ends, payload);
			SpoolFormat.WritePrefix(buffer, frameLength, batch.Count, Now.UtcTicks, checksum);

			segment.Writer!.Write(buffer, 0, frameLength);
			segment.Writer.Flush();
			SyncForAppend();
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
		var frame = new Frame(segment.Sequence, segment.Size, frameLength, batch.Count);
		segment.Size += frameLength;
		segment.Frames++;
		var node = _frames.AddLast(frame);
		_byPosition[frame.Start] = node;
		_head = frame.End;
		batch.Start = frame.Start;
		batch.End = frame.End;
		_stats.AppendedBatches++;
		_stats.AppendedRecords += batch.Count;
	}

	/// <summary>Makes room for a frame in the active segment, or in a new one. <c>false</c> when the directory is full.</summary>
	private bool Reserve(int frameLength)
	{
		while (true)
		{
			if (_active is { } current && current.Size > SpoolFormat.HeaderSize && current.Size + frameLength > _options.SegmentMaxBytes)
				CloseActive();
			TryReclaim();

			var needsSegment = _active is null;
			var extra = needsSegment ? SpoolFormat.HeaderSize + frameLength : frameLength;
			if (UsedBytes() + extra <= _mainMaxBytes)
			{
				if (needsSegment)
					OpenNewSegment();
				return true;
			}
			// nothing in the active segment is waiting for an export: let it go, it makes room
			if (_active is { Frames: 0 } idle && idle.Size > SpoolFormat.HeaderSize)
			{
				CloseActive();
				continue;
			}
			if (_options.FullMode == SpoolFullMode.DropOldest && EvictOldest())
				continue;
			return false;
		}
	}

	private long UsedBytes()
	{
		long bytes = 2L * SpoolFormat.CheckpointSlotSize;
		foreach (var segment in _segments.Values)
			bytes += segment.Size;
		return bytes;
	}

	private void CloseActive()
	{
		var segment = _active!;
		try
		{
			segment.Writer?.Flush();
			if (segment.Writer is FileSystemStream fss && _options.Durability != SpoolDurability.OsBuffered)
				fss.Flush(true);
		}
		finally
		{
			segment.Closed = true;
			CloseWriter(segment);
			_active = null;
		}
	}

	private void OpenNewSegment()
	{
		var sequence = _nextSequence++;
		var path = _fs.Path.Combine(_segmentsDirectory, sequence.ToString("D16", System.Globalization.CultureInfo.InvariantCulture) + ".seg");
		var header = new byte[SpoolFormat.HeaderSize];
		SpoolFormat.WriteHeader(header, sequence, Now.UtcTicks);
		var stream = _fs.File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
		try
		{
			stream.Write(header, 0, header.Length);
			stream.Flush();
			if (_options.Durability == SpoolDurability.FsyncPerBatch)
				stream.Flush(true);
		}
		catch
		{
			stream.Dispose();
			TryDelete(path);
			throw;
		}
		var segment = new Segment(sequence, path)
		{
			Size = header.Length,
			Writer = stream
		};
		_segments[sequence] = segment;
		_active = segment;
		_head = new SpoolPosition(sequence, segment.Size);
	}

	/// <summary>Opens the writer of a segment that recovery found, cut back to the size that was good.</summary>
	private void OpenWriter(Segment segment)
	{
		var stream = _fs.File.Open(segment.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
		try
		{
			stream.SetLength(segment.Size);
			stream.Seek(segment.Size, SeekOrigin.Begin);
		}
		catch
		{
			stream.Dispose();
			throw;
		}
		segment.Writer = stream;
	}

	private void SyncForAppend()
	{
		switch (_options.Durability)
		{
			case SpoolDurability.FsyncPerBatch:
				SyncActive();
				break;
			case SpoolDurability.FsyncInterval:
				var now = Now.UtcTicks;
				if (now - _lastSyncTicks >= _options.FsyncInterval.Ticks)
				{
					SyncActive();
					_lastSyncTicks = now;
				}
				break;
		}
	}

	private void SyncActive()
	{
		if (_active?.Writer is FileSystemStream stream)
			stream.Flush(true);
	}

	/// <summary>Takes the oldest closed segment off the disk, with every frame in it that is not being exported. <c>false</c> when there is none.</summary>
	private bool EvictOldest()
	{
		Segment? oldest = null;
		foreach (var segment in _segments.Values)
		{
			oldest = segment;
			break;
		}
		if (oldest is null || !oldest.Closed)
			return false;
		for (var node = _frames.First; node is not null; node = node.Next)
			if (node.Value.Start.Segment == oldest.Sequence && node.Value.State == FrameState.Leased)
				return false;

		if (_deadLetterSpool is not null && (_options.DeadLetterOn & DeadLetterReason.Evicted) != 0 && !KeepEvicted(oldest))
			return false;

		for (var node = _frames.First; node is not null;)
		{
			var next = node.Next;
			var frame = node.Value;
			if (frame.Start.Segment == oldest.Sequence)
			{
				if (frame.State == FrameState.Appended)
					_stats.EvictedRecords += frame.Count;
				_frames.Remove(node);
				_byPosition.Remove(frame.Start);
				oldest.Frames--;
			}
			node = next;
		}
		// persist where the next run starts, then the file can go
		WriteCheckpoint(force: true);
		Reclaim();
		return !_segments.ContainsKey(oldest.Sequence);
	}

	/// <summary>The records that eviction takes off the disk go to the dead letter queue first. <c>false</c> when it cannot take them: nothing is evicted then.</summary>
	private bool KeepEvicted(Segment segment)
	{
		var letters = new List<byte[]>();
		foreach (var frame in _frames)
		{
			if (frame.Start.Segment != segment.Sequence || frame.State != FrameState.Appended)
				continue;
			using var batch = ReadFrame(frame);
			if (batch is null)
				continue;
			for (var i = 0; i < batch.Count; i++)
				letters.Add(
					DeadLetterStore.Encode(DeadLetterReason.Evicted, 0, default, BuffersExtensions.ToArray(batch.Record(i)), frame.Start, Now.UtcTicks)
				);
		}
		if (letters.Count == 0)
			return true;
		if (_deadLetterSpool!.AppendNow(DeadLetterStore.Batch(letters)) != SpoolAppend.Appended)
		{
			_stats.WriteFailures++;
			return false;
		}
		_stats.DeadLetteredRecords += letters.Count;
		return true;
	}

	private async Task WaitForAsync(Task changed, TimeSpan? delay, CancellationToken ctx)
	{
		var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var registration = ctx.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled);
		using var stop = new CancellationTokenSource();
		var timer = delay is { } wait ? _time.DelayAsync(wait, stop.Token) : null;
		var tasks = timer is null
			? [
				changed,
				cancelled.Task
			]
			: new[]
			{
				changed,
				cancelled.Task,
				timer
			};
		await Task.WhenAny(tasks).ConfigureAwait(false);
#if NET8_0_OR_GREATER
		await stop.CancelAsync().ConfigureAwait(false);
#else
		stop.Cancel();
#endif
		ctx.ThrowIfCancellationRequested();
	}
}
