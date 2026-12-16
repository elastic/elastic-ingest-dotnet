// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// The records of a <see cref="DiskSpool"/> as a <see cref="PipeReader"/>: the batches that are leased, one after the other, as one stream of bytes. A consumer
/// copies it to a network connection, a response, or another pipeline, and the spool is the buffer in between.
/// <para>The bytes are the memory of the spool as it is, without a copy. A batch ends (every record is done, the batch leaves the spool) when the
/// consumer advanced past its last byte, so a record that was only half read is read again after a restart: delivery is at least once, as it is for a channel.
/// <see cref="Complete"/> gives the batches back that were not advanced past, and they are leased again. Completing with an exception counts for the
/// circuit of the spool as a failed request does.</para>
/// <para>Use it instead of a channel on the same spool, not next to one: both would take the batches.</para>
/// </summary>
public sealed class SpoolPipeReader : PipeReader
{
	private readonly DiskSpool _spool;
	private readonly long _maxBufferedBytes;
	private readonly List<Held> _held = [];
	private readonly object _sync = new();

	private Chunk? _head;
	private Chunk? _tail;
	private int _headOffset;
	private long _end;
	private long _examined;
	private bool _drained;
	private bool _completed;
	private bool _cancelRequested;
	private CancellationTokenSource? _waiting;

	internal SpoolPipeReader(DiskSpool spool, long maxBufferedBytes)
	{
		_spool = spool;
		_maxBufferedBytes = maxBufferedBytes;
	}

	/// <summary>The number of batches this reader holds: leased and not yet advanced past.</summary>
	public int HeldBatches => _held.Count;

	/// <inheritdoc />
	public override bool TryRead(out ReadResult result)
	{
		ThrowIfCompleted();
		if (TakeCancel())
		{
			result = new ReadResult(Buffer(), true, _drained);
			return true;
		}
		if (_end > _examined || _drained)
		{
			result = new ReadResult(Buffer(), false, _drained);
			return true;
		}
		result = default;
		return false;
	}

	/// <inheritdoc />
	public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
	{
		ThrowIfCompleted();
		if (TakeCancel())
			return new ReadResult(Buffer(), true, _drained);

		while (_end <= _examined && !_drained)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			lock (_sync)
			{
				if (_cancelRequested)
				{
					_cancelRequested = false;
					return new ReadResult(Buffer(), true, _drained);
				}
				_waiting = linked;
			}
			SpoolLease? lease;
			try
			{
				lease = await _spool.LeaseAsync(linked.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				// CancelPendingRead
				lock (_sync)
				{
					_waiting = null;
					_cancelRequested = false;
				}
				return new ReadResult(Buffer(), true, _drained);
			}
			finally
			{
				lock (_sync)
					_waiting = null;
			}
			if (lease is null)
			{
				_drained = true;
				break;
			}
			Add(lease);
		}

		// what is there without waiting comes along, up to the budget
		while (!_drained && _end - HeadPosition() < _maxBufferedBytes)
		{
			var more = await _spool.TryLeaseAsync(cancellationToken).ConfigureAwait(false);
			if (more is null)
			{
				_drained = _spool.IsDrained;
				break;
			}
			Add(more);
		}
		return new ReadResult(Buffer(), false, _drained);
	}

	/// <inheritdoc />
	public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

	/// <inheritdoc />
	public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
	{
		ThrowIfCompleted();
		var consumedAt = Resolve(consumed, out var consumedChunk, out var consumedIndex);
		var examinedAt = Resolve(examined, out _, out _);
		if (examinedAt < consumedAt)
			throw new ArgumentOutOfRangeException(nameof(examined), "Examined is before consumed.");
		if (consumedAt < HeadPosition())
			throw new ArgumentOutOfRangeException(nameof(consumed), "Consumed is before what was advanced past already.");
		_examined = Math.Max(_examined, examinedAt);
		if (consumedChunk is not null)
		{
			_head = consumedChunk;
			_headOffset = consumedIndex;
		}

		var done = 0;
		while (done < _held.Count && _held[done].End <= consumedAt)
		{
			var lease = _held[done].Lease;
			var results = new RecordResult[lease.Batch.Count];
			for (var i = 0; i < results.Length; i++)
				results[i] = RecordResult.Done;
			try
			{
				_spool.Complete(lease, results, false);
			}
			finally
			{
				lease.Batch.Dispose();
			}
			done++;
		}
		_held.RemoveRange(0, done);
	}

	/// <inheritdoc />
	public override void CancelPendingRead()
	{
		lock (_sync)
		{
			_cancelRequested = true;
			_waiting?.Cancel();
		}
	}

	/// <inheritdoc />
	public override void Complete(Exception? exception = null)
	{
		if (_completed)
			return;
		_completed = true;
		foreach (var held in _held)
		{
			try
			{
				_spool.Release(held.Lease, exception is not null);
			}
			finally
			{
				held.Lease.Batch.Dispose();
			}
		}
		_held.Clear();
		_head = _tail = null;
	}

	private bool TakeCancel()
	{
		lock (_sync)
		{
			if (!_cancelRequested)
				return false;
			_cancelRequested = false;
			return true;
		}
	}

	private void ThrowIfCompleted()
	{
		if (_completed)
			throw new InvalidOperationException("The reader was completed.");
	}

	private long HeadPosition() => _head is null ? _end : _head.RunningIndex + _headOffset;

	private ReadOnlySequence<byte> Buffer() =>
		_head is null || _tail is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(_head, _headOffset, _tail, _tail.Memory.Length);

	private long Resolve(SequencePosition position, out Chunk? chunk, out int index)
	{
		chunk = position.GetObject() as Chunk;
		index = position.GetInteger();
		if (chunk is null)
			return HeadPosition();
		return chunk.RunningIndex + index;
	}

	// the memory of the batch joins the chain as it is, slice by slice
	private void Add(SpoolLease lease)
	{
		var wasEmpty = _head is null || HeadPosition() >= _end;
		Chunk? first = null;
		foreach (var memory in lease.Batch.Body)
		{
			if (memory.IsEmpty)
				continue;
			var chunk = new Chunk(memory, _end);
			_end += memory.Length;
			if (_tail is not null)
				_tail.Link(chunk);
			_tail = chunk;
			first ??= chunk;
		}
		_held.Add(new Held(lease, _end));
		if (first is not null && wasEmpty)
		{
			_head = first;
			_headOffset = 0;
		}
	}

	private readonly struct Held(SpoolLease lease, long end)
	{
		public SpoolLease Lease { get; } = lease;
		public long End { get; } = end;
	}

	private sealed class Chunk : ReadOnlySequenceSegment<byte>
	{
		public Chunk(ReadOnlyMemory<byte> memory, long runningIndex)
		{
			Memory = memory;
			RunningIndex = runningIndex;
		}

		public void Link(Chunk next) => Next = next;
	}
}
