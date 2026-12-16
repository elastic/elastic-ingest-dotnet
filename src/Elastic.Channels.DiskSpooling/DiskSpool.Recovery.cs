// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

public sealed partial class DiskSpool
{
	private SpoolRecovery _recovery;

	/// <summary>
	/// Takes the lock on the directory and reads what a former run left: the checkpoint, then every segment from it on.
	/// Running it twice gives the same result as running it once.
	/// </summary>
	public ValueTask<SpoolRecovery> RecoverAsync(CancellationToken ctx) => new(Recover(ctx));

	internal SpoolRecovery Recover(CancellationToken ctx)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			if (_recovered)
				return _recovery;

			_fs.Directory.CreateDirectory(_options.Directory);
			_fs.Directory.CreateDirectory(_segmentsDirectory);
			try
			{
				_lock = _fs.File.Open(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
			}
			catch (IOException e)
			{
				throw new InvalidOperationException(
					$"The spool directory '{_options.Directory}' is in use by another spool. A directory belongs to one channel in one process.",
					e
				);
			}

			var checkpoint = ReadCheckpoint();
			_checkpointed = checkpoint;
			_head = checkpoint;
			_lastCheckpointTicks = Now.UtcTicks;
			_lastSyncTicks = Now.UtcTicks;

			var found = new SortedDictionary<long, string>();
			foreach (var path in _fs.Directory.EnumerateFiles(_segmentsDirectory, "*.seg"))
			{
				var name = _fs.Path.GetFileNameWithoutExtension(path);
				if (long.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var sequence))
					found[sequence] = path;
			}

			var highestFound = found.Count > 0 ? found.Keys.Max() : 0;
			var highest = Math.Max(highestFound, checkpoint.Segment);
			_nextSequence = highest + 1;

			long records = 0;
			long batches = 0;
			foreach (var entry in found)
			{
				var sequence = entry.Key;
				var path = entry.Value;
				ctx.ThrowIfCancellationRequested();
				if (sequence < checkpoint.Segment)
				{
					TryDelete(path);
					continue;
				}
				var isTail = sequence == highestFound;
				var segment = ScanSegment(sequence, path, sequence == checkpoint.Segment ? checkpoint.Offset : 0, isTail);
				if (segment is null)
					continue;
				_segments[sequence] = segment;
				// a segment from an earlier run is on disk whatever the budget says: it takes a unit when one is free, and is not counted otherwise
				segment.Unit = _registration?.TryAcquire();
				foreach (var frame in _frames.Where(f => f.Start.Segment == sequence))
				{
					records += frame.Count;
					batches++;
					segment.Frames++;
				}
				if (isTail)
				{
					segment.Closed = segment.Size >= _options.SegmentMaxBytes;
					if (!segment.Closed)
						_active = segment;
				}
				else
					segment.Closed = true;
				_head = new SpoolPosition(sequence, segment.Size);
			}
			if (_head < checkpoint)
				_head = checkpoint;

			_stats.RecoveredRecords = records;
			_recovery = new SpoolRecovery(records, batches);
			_recovered = true;
			_deadLetterSpool?.Recover(ctx);
			try
			{
				Reclaim();
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				_stats.WriteFailures++;
			}
		}
		Signal();
		return _recovery;
	}

	private SpoolPosition ReadCheckpoint()
	{
		if (!_fs.File.Exists(_checkpointPath))
			return default;
		byte[] bytes;
		try
		{
			bytes = _fs.File.ReadAllBytes(_checkpointPath);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			return default;
		}
		var best = default(SpoolPosition);
		ulong bestGeneration = 0;
		for (var slot = 0; slot < 2 && (slot + 1) * SpoolFormat.CheckpointSlotSize <= bytes.Length; slot++)
		{
			if (
				SpoolFormat.TryReadCheckpoint(
					bytes.AsSpan(slot * SpoolFormat.CheckpointSlotSize),
					out var generation,
					out var segment,
					out var offset
				) && generation >= bestGeneration
			)
			{
				bestGeneration = generation;
				best = new SpoolPosition(segment, offset);
			}
		}
		_generation = bestGeneration;
		return best;
	}

	/// <summary>Reads one segment from <paramref name="from"/>, adds its frames, and cuts a torn end off the last segment. <c>null</c> when the segment is not usable.</summary>
	private Segment? ScanSegment(long sequence, string path, long from, bool isTail)
	{
		try
		{
			return ScanOpenSegment(sequence, path, from, isTail);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			// a segment that cannot be read is kept for an operator, not deleted and not guessed at
			_stats.WriteFailures++;
			for (var node = _frames.Last; node is not null && node.Value.Start.Segment == sequence;)
			{
				var previous = node.Previous;
				_byPosition.Remove(node.Value.Start);
				_frames.Remove(node);
				node = previous;
			}
			Quarantine(path);
			return null;
		}
	}

	private Segment? ScanOpenSegment(long sequence, string path, long from, bool isTail)
	{
		Stream stream;
		try
		{
			stream = _fs.File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			Quarantine(path);
			return null;
		}
		using (stream)
		{
			var length = stream.Length;
			var header = new byte[SpoolFormat.HeaderSize];
			var read = ReadFully(stream, header, header.Length);
			if (read < SpoolFormat.HeaderSize && isTail)
			{
				// a segment that was created and not written to: the process died while it opened it
				stream.Dispose();
				TryDelete(path);
				return null;
			}
			var target = "";
			var dataStart = (long)SpoolFormat.HeaderSize;
			var targetLength = 0;
			var valid = read >= SpoolFormat.HeaderSize && SpoolFormat.TryReadHeader(header, out var recorded, out targetLength) && recorded == sequence;
			if (valid)
			{
				var targetBytes = new byte[targetLength];
				if (ReadFully(stream, targetBytes, targetLength) < targetLength)
				{
					if (isTail)
					{
						// the target was not written completely: nothing else was either
						stream.Dispose();
						TryDelete(path);
						return null;
					}
					valid = false;
				}
				else if (!SpoolFormat.TargetMatches(header, targetBytes))
					valid = false;
				else
				{
					target = Encoding.UTF8.GetString(targetBytes);
					dataStart = SpoolFormat.HeaderLength(targetLength);
				}
			}
			if (!valid)
			{
				stream.Dispose();
				Quarantine(path);
				return null;
			}

			var segment = new Segment(sequence, path)
			{
				Size = length,
				DataStart = dataStart,
				Target = target
			};
			var position = Math.Max(from, dataStart);
			var prefix = new byte[SpoolFormat.FramePrefixSize];
			var validEnd = position;
			while (position < length)
			{
				stream.Position = position;
				if (length - position < SpoolFormat.FramePrefixSize || ReadFully(stream, prefix, prefix.Length) < prefix.Length)
					break;
				SpoolFormat.ReadPrefix(prefix, out var frameLength, out var count, out var checksum);
				if (frameLength == 0 || frameLength < SpoolFormat.FramePrefixSize + 4L * count || frameLength > length - position)
				{
					if (!isTail)
						_stats.CorruptBatches++;
					break;
				}
				var body = ArrayPool<byte>.Shared.Rent((int)frameLength - SpoolFormat.FramePrefixSize);
				try
				{
					var bodyLength = (int)frameLength - SpoolFormat.FramePrefixSize;
					if (ReadFully(stream, body, bodyLength) < bodyLength)
						break;
					var endsLength = (int)count * 4;
					var ok = SpoolFormat.Checksum(body.AsSpan(0, endsLength), body.AsSpan(endsLength, bodyLength - endsLength)) == checksum;
					var atEnd = position + frameLength == length;
					if (ok)
						AddFrame(new Frame(sequence, position, (int)frameLength, (int)count)
						{
							Ticks = SpoolFormat.ReadTicks(prefix)
						});
					else if (isTail && atEnd)
						break; // the last write of a process that died
					else
						_stats.CorruptBatches++;
					position += frameLength;
					validEnd = position;
				}
				finally
				{
					ArrayPool<byte>.Shared.Return(body);
				}
			}

			if (validEnd < length)
			{
				if (isTail)
				{
					stream.SetLength(validEnd);
					stream.Flush();
					_stats.TruncatedBytes += length - validEnd;
					segment.Size = validEnd;
				}
				else
					segment.Size = length;
			}
			return segment;
		}
	}

	private void AddFrame(Frame frame)
	{
		var node = _frames.AddLast(frame);
		_byPosition[frame.Start] = node;
	}

	private static int ReadFully(Stream stream, byte[] buffer, int count)
	{
		var total = 0;
		while (total < count)
		{
			var n = stream.Read(buffer, total, count - total);
			if (n == 0)
				break;
			total += n;
		}
		return total;
	}

	private void Quarantine(string path)
	{
		try
		{
			_fs.Directory.CreateDirectory(_quarantineDirectory);
			var target = _fs.Path.Combine(_quarantineDirectory, _fs.Path.GetFileName(path));
			if (_fs.File.Exists(target))
				_fs.File.Delete(target);
			_fs.File.Move(path, target);
			_stats.QuarantinedSegments++;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			_stats.WriteFailures++;
		}
	}

	private bool TryDelete(string path)
	{
		try
		{
			_fs.File.Delete(path);
			return true;
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			_stats.WriteFailures++;
			return false;
		}
	}
}
