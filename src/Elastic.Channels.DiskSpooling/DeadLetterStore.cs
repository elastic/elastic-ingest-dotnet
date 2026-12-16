// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

/// <summary>A record that did not reach Elasticsearch, with what is known about why.</summary>
public sealed class DeadLetter
{
	internal DeadLetter(
		SpoolLease lease,
		DeadLetterReason reason,
		int status,
		ReadOnlyMemory<byte> error,
		ReadOnlyMemory<byte> record,
		SpoolPosition origin,
		DateTimeOffset at,
		SpoolPosition position
	)
	{
		Lease = lease;
		Reason = reason;
		Status = status;
		Error = error;
		Record = record;
		Origin = origin;
		At = at;
		Position = position;
	}

	internal SpoolLease Lease { get; }

	/// <summary>Why the record is here.</summary>
	public DeadLetterReason Reason { get; }

	/// <summary>The status of the item, 0 when there was none.</summary>
	public int Status { get; }

	/// <summary>The error the server gave, as JSON; empty when there was none.</summary>
	public ReadOnlyMemory<byte> Error { get; }

	/// <summary>The bytes of the record as they were sent: the action line, and the source line when there is one.</summary>
	public ReadOnlyMemory<byte> Record { get; }

	/// <summary>Where the record was in the spool.</summary>
	public SpoolPosition Origin { get; }

	/// <summary>When the record was put here.</summary>
	public DateTimeOffset At { get; }

	/// <summary>Where the letter is in the queue.</summary>
	public SpoolPosition Position { get; }
}

/// <summary>
/// The records a <see cref="DiskSpool"/> could not deliver, kept on disk next to it. A letter is written and synced before the spool
/// moves past the batch it came from, so a record is never lost between the two: after a crash it can be there twice, not zero times.
/// Read the letters, fix what is wrong, <see cref="ReplayAsync"/> them into the spool, and acknowledge what you are done with.
/// </summary>
public sealed class DeadLetterStore
{
	private const int TrailerSize = 40;
	private readonly DiskSpool _owner;
	private readonly DiskSpool _queue;

	internal DeadLetterStore(DiskSpool owner, DiskSpool queue)
	{
		_owner = owner;
		_queue = queue;
	}

	/// <summary>The letters in the queue, handed out or not.</summary>
	public long Count => _queue.Statistics.PendingRecords;

	/// <summary>
	/// The next letters, at most <paramref name="max"/>, oldest first. They stay in the queue until they are acknowledged:
	/// after a restart they are there again. Letters that were read are not handed out again by this run.
	/// </summary>
	public ValueTask<IReadOnlyList<DeadLetter>> ReadAsync(int max, CancellationToken ctx)
	{
		var letters = new List<DeadLetter>();
		while (letters.Count < max)
		{
			ctx.ThrowIfCancellationRequested();
			var lease = _queue.LeaseNow();
			if (lease is null)
				break;
			var batch = lease.Batch;
			for (var i = 0; i < batch.Count && letters.Count < max + batch.Count; i++)
				letters.Add(Decode(lease, batch, i));
		}
		return new ValueTask<IReadOnlyList<DeadLetter>>(letters);
	}

	/// <summary>
	/// Letters are done with: they leave the queue. Letters of the same batch go together, and the queue forgets a batch once every
	/// letter of it was acknowledged.
	/// </summary>
	public ValueTask AcknowledgeAsync(IEnumerable<DeadLetter> letters, CancellationToken ctx)
	{
		var byLease = new Dictionary<SpoolLease, int>();
		foreach (var letter in letters)
		{
			byLease.TryGetValue(letter.Lease, out var n);
			byLease[letter.Lease] = n + 1;
		}
		foreach (var pair in byLease)
		{
			ctx.ThrowIfCancellationRequested();
			if (pair.Value != pair.Key.Batch.Count)
				throw new InvalidOperationException("The letters of one batch are acknowledged together: pass all the letters ReadAsync returned for it.");
			_queue.Complete(pair.Key, Done(pair.Key.Batch.Count), false);
			pair.Key.Batch.Dispose();
		}
		return default;
	}

	/// <summary>
	/// Puts the records of the letters that <paramref name="select"/> picks back in the spool, as new batches, and acknowledges every
	/// letter that was read. Returns the number of records that were put back. A letter that is not picked is acknowledged too:
	/// it was looked at and is not wanted. Letters are not acknowledged when the spool could not take what was picked.
	/// </summary>
	public async ValueTask<int> ReplayAsync(int max, Func<DeadLetter, bool> select, CancellationToken ctx)
	{
		var letters = await ReadAsync(max, ctx).ConfigureAwait(false);
		var picked = new List<DeadLetter>();
		foreach (var letter in letters)
			if (select(letter))
				picked.Add(letter);
		foreach (var letter in picked)
		{
			var bytes = letter.Record.ToArray();
			var batch = new RecordBatch(
				new ReadOnlySequence<byte>(bytes),
				[
					bytes.Length
				]
			);
			if (await _owner.AppendAsync(batch, ctx).ConfigureAwait(false) != SpoolAppend.Appended)
			{
				batch.Dispose();
				throw new InvalidOperationException("The spool could not take the letters back: it is full or its disk failed. Nothing was acknowledged.");
			}
		}
		await AcknowledgeAsync(letters, ctx).ConfigureAwait(false);
		return picked.Count;
	}

	private static RecordResult[] Done(int count)
	{
		var results = new RecordResult[count];
		for (var i = 0; i < count; i++)
			results[i] = RecordResult.Done;
		return results;
	}

	internal static byte[] Encode(DeadLetterReason reason, int status, ReadOnlySpan<byte> error, ReadOnlySpan<byte> record, SpoolPosition origin, long ticks)
	{
		var bytes = new byte[TrailerSize + error.Length + record.Length];
		bytes[0] = 1;
		bytes[1] = (byte)reason;
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), status);
		BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), origin.Segment);
		BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), origin.Offset);
		BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), ticks);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), error.Length);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(36), record.Length);
		error.CopyTo(bytes.AsSpan(TrailerSize));
		record.CopyTo(bytes.AsSpan(TrailerSize + error.Length));
		return bytes;
	}

	/// <summary>One batch of letters: one record in the queue for every letter.</summary>
	internal static RecordBatch Batch(List<byte[]> letters)
	{
		var ends = new int[letters.Count];
		var total = 0;
		for (var i = 0; i < letters.Count; i++)
		{
			total += letters[i].Length;
			ends[i] = total;
		}
		var all = new byte[total];
		var at = 0;
		foreach (var letter in letters)
		{
			letter.CopyTo(all, at);
			at += letter.Length;
		}
		return new RecordBatch(new ReadOnlySequence<byte>(all), ends);
	}

	private static DeadLetter Decode(SpoolLease lease, RecordBatch batch, int index)
	{
		var bytes = BuffersExtensions.ToArray(batch.Record(index));
		var errorLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(32));
		var recordLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(36));
		return new DeadLetter(
			lease,
			(DeadLetterReason)bytes[1],
			BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)),
			new ReadOnlyMemory<byte>(bytes, TrailerSize, errorLength),
			new ReadOnlyMemory<byte>(bytes, TrailerSize + errorLength, recordLength),
			new SpoolPosition(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16))),
			new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24)), TimeSpan.Zero),
			batch.Start
		);
	}
}
