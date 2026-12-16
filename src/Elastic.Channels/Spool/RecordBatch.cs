// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;

namespace Elastic.Channels.Spool;

/// <summary>
/// A batch of records: the bytes of several events as they go on the wire, one after the other, and where each of them ends.
/// <para>The body is a <see cref="ReadOnlySequence{T}"/>, so it can be the memory a batch was written to, a slice of a file that was read or
/// a mapped view, and so it can be sent without a copy. <see cref="Select"/> picks some of the records of a batch, for a retry,
/// as a new batch over the same memory.</para>
/// </summary>
public sealed class RecordBatch : IDisposable
{
	private readonly IDisposable? _owner;
	private readonly int[] _ends;

	/// <summary>Creates a batch.</summary>
	/// <param name="body">The bytes of all records.</param>
	/// <param name="ends">For each record the offset in <paramref name="body"/> where it ends, so the first record is <c>body[0..ends[0]]</c>.</param>
	/// <param name="events">
	/// The events the records were written from, in the same order, while they are still in memory ("hot"), so that callbacks that take an event
	/// still get one. <c>null</c> for a batch that was read from disk.
	/// </param>
	/// <param name="owner">Whatever holds the memory of <paramref name="body"/>, disposed with the batch.</param>
	public RecordBatch(ReadOnlySequence<byte> body, int[] ends, object[]? events = null, IDisposable? owner = null)
	{
		if (events is not null && events.Length != ends.Length)
			throw new ArgumentException("A batch has one event for every record, or none.", nameof(events));
		if (ends.Length > 0 && ends[ends.Length - 1] != body.Length)
			throw new ArgumentException("The last record has to end where the body ends.", nameof(ends));
		Body = body;
		_ends = ends;
		Events = events;
		_owner = owner;
	}

	/// <summary>The bytes of all records, one after the other.</summary>
	public ReadOnlySequence<byte> Body { get; }

	/// <summary>The number of records.</summary>
	public int Count => _ends.Length;

	/// <summary>For each record the offset in <see cref="Body"/> where it ends.</summary>
	public ReadOnlySpan<int> Ends => _ends;

	/// <summary>The events the records were written from, in the same order, or <c>null</c> when they are not in memory any more.</summary>
	public object[]? Events { get; }

	/// <summary>
	/// Where the records are sent, as the channel names it (for Elasticsearch the bulk path and query), or <c>null</c> for the destination the
	/// channel has now. A spool keeps it with the records and gives it back on a lease, so that a record that waited across a restart, or across a
	/// change of configuration, goes where it was written for.
	/// </summary>
	public string? Target { get; set; }

	/// <summary>Where the batch starts in the spool, once it was appended.</summary>
	public SpoolPosition Start { get; set; }

	/// <summary>Where the batch ends in the spool, once it was appended.</summary>
	public SpoolPosition End { get; set; }

	/// <summary>The bytes of record <paramref name="index"/>.</summary>
	public ReadOnlySequence<byte> Record(int index)
	{
		var from = index == 0 ? 0 : _ends[index - 1];
		return Body.Slice(from, _ends[index] - from);
	}

	/// <summary>
	/// The records for which <paramref name="keep"/> is <c>true</c>, as a batch of its own over the same memory: no byte is copied, and a run of
	/// records that were next to each other stays one slice. The result holds no memory of its own, so it is valid while this batch is.
	/// </summary>
	public RecordBatch Select(ReadOnlySpan<bool> keep)
	{
		if (keep.Length != Count)
			throw new ArgumentException("One flag for every record is needed.", nameof(keep));

		var kept = 0;
		for (var i = 0; i < keep.Length; i++)
			if (keep[i])
				kept++;
		if (kept == Count)
			return new RecordBatch(Body, _ends, Events)
			{
				Start = Start,
				End = End,
				Target = Target
			};
		if (kept == 0)
			return new RecordBatch(ReadOnlySequence<byte>.Empty, [], Events is null ? null : [])
			{
				Start = Start,
				End = End,
				Target = Target
			};

		var ends = new int[kept];
		var events = Events is null ? null : new object[kept];
		var chain = new SegmentChain();
		var at = 0;
		var length = 0;
		for (var i = 0; i < Count; i++)
		{
			if (!keep[i])
				continue;
			var from = i == 0 ? 0 : _ends[i - 1];
			chain.Append(Body.Slice(from, _ends[i] - from));
			length += _ends[i] - from;
			ends[at] = length;
			if (events is not null)
				events[at] = Events![i];
			at++;
		}
		return new RecordBatch(chain.ToSequence(), ends, events)
		{
			Start = Start,
			End = End,
			Target = Target
		};
	}

	/// <summary>Releases the memory the batch holds, if it holds any.</summary>
	public void Dispose() => _owner?.Dispose();

	/// <summary>Builds a sequence from slices of another one, joining the slices that are next to each other in the same memory.</summary>
	private sealed class SegmentChain
	{
		private Piece? _first;
		private Piece? _last;

		public void Append(ReadOnlySequence<byte> slice)
		{
			foreach (var memory in Enumerate(slice))
			{
				if (memory.IsEmpty)
					continue;
				if (_last is not null && TryJoin(_last.Memory, memory, out var joined))
				{
					_last.Replace(joined);
					continue;
				}
				var piece = new Piece(memory, _last);
				_first ??= piece;
				_last = piece;
			}
		}

		public ReadOnlySequence<byte> ToSequence() =>
			_first is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(_first, 0, _last!, _last!.Memory.Length);

		private static IEnumerable<ReadOnlyMemory<byte>> Enumerate(ReadOnlySequence<byte> sequence)
		{
			var list = new List<ReadOnlyMemory<byte>>();
			foreach (var memory in sequence)
				list.Add(memory);
			return list;
		}

		// two slices that are next to each other in one array are one slice
		private static bool TryJoin(ReadOnlyMemory<byte> left, ReadOnlyMemory<byte> right, out ReadOnlyMemory<byte> joined)
		{
			joined = default;
			if (
				!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(left, out var l) ||
				!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(right, out var r)
			)
				return false;
			if (!ReferenceEquals(l.Array, r.Array) || l.Offset + l.Count != r.Offset)
				return false;
			joined = new ReadOnlyMemory<byte>(l.Array!, l.Offset, l.Count + r.Count);
			return true;
		}

		private sealed class Piece : ReadOnlySequenceSegment<byte>
		{
			public Piece(ReadOnlyMemory<byte> memory, Piece? previous)
			{
				Memory = memory;
				if (previous is null)
					return;
				RunningIndex = previous.RunningIndex + previous.Memory.Length;
				previous.Next = this;
			}

			public void Replace(ReadOnlyMemory<byte> memory) => Memory = memory;
		}
	}
}
