// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO.Abstractions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

/// <summary>What a disk spool does when its directory has no room for the next batch.</summary>
public enum SpoolFullMode
{
	/// <summary>Wait for room: the inbound loop stops, the channel's own buffer fills and its full mode applies. Nothing is lost by the spool.</summary>
	Wait = 0,

	/// <summary>The batch is not persisted. It is exported from memory only, and counted as not durable.</summary>
	DropNewest,

	/// <summary>The oldest segments that are not being exported are evicted to make room, and their records are counted as evicted.</summary>
	DropOldest
}

/// <summary>Why a record is put in the dead letter queue.</summary>
[Flags]
public enum DeadLetterReason
{
	/// <summary>None: nothing is dead lettered.</summary>
	None = 0,

	/// <summary>The server refused the record and never will accept it.</summary>
	Rejected = 1,

	/// <summary>The record ran out of retries.</summary>
	Exhausted = 2,

	/// <summary>The spool was full and <see cref="SpoolFullMode.DropOldest"/> took the segment the record was in off the disk.</summary>
	Evicted = 4,

	/// <summary>The record was older than <see cref="DiskSpoolOptions.MaxAge"/> when it was its turn to be exported.</summary>
	Expired = 8
}

/// <summary>When the spool asks the operating system to write to the device.</summary>
public enum SpoolDurability
{
	/// <summary>Never. A batch survives a crash of the process, not of the machine.</summary>
	OsBuffered = 0,

	/// <summary>After every batch. A batch that was appended survives a crash of the machine.</summary>
	FsyncPerBatch,

	/// <summary>When <see cref="DiskSpoolOptions.FsyncInterval"/> has passed since the last time. A crash of the machine loses at most one interval.</summary>
	FsyncInterval
}

/// <summary>A record that left the spool without being delivered.</summary>
public readonly struct SpoolRecordEnd
{
	/// <summary>Creates the description of a record that ended without being delivered.</summary>
	public SpoolRecordEnd(RecordOutcome outcome, int status, ReadOnlyMemory<byte> error, ReadOnlyMemory<byte> record)
	{
		Outcome = outcome;
		Status = status;
		Error = error;
		Record = record;
	}

	/// <summary><see cref="RecordOutcome.Reject"/> or <see cref="RecordOutcome.Exhausted"/>.</summary>
	public RecordOutcome Outcome { get; }

	/// <summary>The status of the item, 0 when there was none.</summary>
	public int Status { get; }

	/// <summary>The error the server gave, as JSON; empty when there was none.</summary>
	public ReadOnlyMemory<byte> Error { get; }

	/// <summary>The bytes of the record as they were written.</summary>
	public ReadOnlyMemory<byte> Record { get; }
}

/// <summary>The options of a <see cref="DiskSpool"/>.</summary>
public sealed class DiskSpoolOptions
{
	/// <summary>The directory of the spool. One spool, one process, one channel: a second spool on the directory fails.</summary>
	public string Directory { get; set; } = string.Empty;

	/// <summary>All file access of the spool goes through this. The real file system by default.</summary>
	public IFileSystem FileSystem { get; set; } = new System.IO.Abstractions.FileSystem();

	/// <summary>The time of the spool: ages, checkpoints, fsync intervals and the circuit. A test passes a fake.</summary>
	public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

	/// <summary>A segment is closed when the next batch would take it past this size. A batch is never split, so one that is larger gets a segment of its own. Default 64 MiB.</summary>
	public long SegmentMaxBytes { get; set; } = 64L * 1024 * 1024;

	/// <summary>The most the directory of the spool takes on disk, all files together. It is a hard limit. At least twice <see cref="SegmentMaxBytes"/>. Default 2 GiB.</summary>
	public long MaxBytes { get; set; } = 2L * 1024 * 1024 * 1024;

	/// <summary>
	/// A budget this spool shares with others (spools of other channels, or anything else on a <see cref="GuaranteedBudget"/>). One unit is one
	/// segment file: a segment takes a unit when it is created and gives it back when it is deleted. <c>null</c>, the default, is no sharing; the
	/// spool is bounded by <see cref="MaxBytes"/> only, which stays a limit next to the budget. With <see cref="SpoolFullMode.Wait"/> a spool that
	/// cannot get a unit waits for one; with <see cref="SpoolFullMode.DropOldest"/> it evicts its own oldest segment first, and gives segments up when
	/// the budget asks for units back for a spool that is inside its guarantee (never a segment that has a batch in flight).
	/// </summary>
	public GuaranteedBudget? Budget { get; set; }

	/// <summary>The units (segments) of <see cref="Budget"/> kept free for this spool while it holds fewer. Default 0.</summary>
	public long BudgetGuarantee { get; set; }

	/// <summary>The share of the borrowed units of <see cref="Budget"/>, relative to the other registrations, when the budget is weighted. At least 1. Default 1.</summary>
	public int BudgetWeight { get; set; } = 1;

	/// <summary>
	/// The longest a batch waits on disk. A batch that is older when it is its turn to be exported is not sent: its records are counted as expired,
	/// and kept in the dead letter queue when <see cref="DeadLetterOn"/> has <see cref="DeadLetterReason.Expired"/>. Age is that of the batch
	/// when it was appended, and survives a restart. <c>null</c>, the default, keeps batches until they are exported.
	/// </summary>
	public TimeSpan? MaxAge { get; set; }

	/// <summary>
	/// The most memory the spool holds for batches that were appended and not leased yet. A batch within it is kept as it was written, with its events,
	/// and is exported from that memory without being read back from disk, so the callbacks of the channel get the events of what was rejected or
	/// ran out of retries. A batch beyond it, or one that is leased again after a restart or a failed request, is read from disk, and has no events.
	/// <c>0</c> turns it off. Default 32 MiB.
	/// </summary>
	public long HotCacheMaxBytes { get; set; } = 32L * 1024 * 1024;

	/// <summary>What happens when <see cref="MaxBytes"/> is reached.</summary>
	public SpoolFullMode FullMode { get; set; } = SpoolFullMode.Wait;

	/// <summary>See <see cref="SpoolDurability"/>.</summary>
	public SpoolDurability Durability { get; set; } = SpoolDurability.FsyncInterval;

	/// <summary>The interval of <see cref="SpoolDurability.FsyncInterval"/>. Default 1 second.</summary>
	public TimeSpan FsyncInterval { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>The checkpoint, the place the next run starts from, is written at most this often. Default 1 second. A smaller interval means fewer records are sent twice after a crash.</summary>
	public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>How many whole-request failures in a row stop the spool from leasing batches. Default 2.</summary>
	public int CircuitThreshold { get; set; } = 2;

	/// <summary>How long the circuit stays open before it lets one batch through. Doubles with every failed probe. Default 1 second.</summary>
	public TimeSpan CircuitBackoff { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>The longest the circuit stays open. Default 1 minute.</summary>
	public TimeSpan CircuitBackoffMax { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>Which records are kept in the dead letter queue, under <c>dlq/</c>. Default: rejected and out of retries. <see cref="DeadLetterReason.None"/> turns the queue off.</summary>
	public DeadLetterReason DeadLetterOn { get; set; } = DeadLetterReason.Rejected | DeadLetterReason.Exhausted;

	/// <summary>
	/// The most the dead letter queue takes on disk, part of <see cref="MaxBytes"/>: the spool itself has the rest. When it is full the oldest
	/// letters are dropped and counted. <c>null</c> is a tenth of <see cref="MaxBytes"/>, and at least 4 KiB.
	/// </summary>
	public long? DeadLetterMaxBytes { get; set; }

	/// <summary>Called for every record that was rejected or ran out of retries, once, on the thread that completed its batch.</summary>
	public Action<SpoolRecordEnd>? RecordEnded { get; set; }

	internal long EffectiveDeadLetterMaxBytes => DeadLetterOn == DeadLetterReason.None ? 0 : Math.Max(DeadLetterMaxBytes ?? MaxBytes / 10, 4096);

	internal void Validate()
	{
		if (string.IsNullOrWhiteSpace(Directory))
			throw new ArgumentException("A disk spool needs a directory.", nameof(Directory));
		if (SegmentMaxBytes < 1024)
			throw new ArgumentOutOfRangeException(nameof(SegmentMaxBytes), "A segment is at least 1 KiB.");
		if (MaxBytes < 2 * SegmentMaxBytes)
			throw new ArgumentOutOfRangeException(nameof(MaxBytes), "MaxBytes is at least twice SegmentMaxBytes, or the spool cannot roll over.");
		if (DeadLetterOn != DeadLetterReason.None && MaxBytes - EffectiveDeadLetterMaxBytes < 2 * SegmentMaxBytes)
			throw new ArgumentOutOfRangeException(
				nameof(DeadLetterMaxBytes),
				"The spool needs room for two segments next to its dead letter queue: raise MaxBytes, or turn the queue off with DeadLetterOn."
			);
		if (HotCacheMaxBytes < 0)
			throw new ArgumentOutOfRangeException(nameof(HotCacheMaxBytes), "The hot cache is not negative; 0 turns it off.");
		if (MaxAge is { } maxAge && maxAge <= TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(MaxAge), "MaxAge is positive, or null for no limit.");
		if (BudgetGuarantee < 0)
			throw new ArgumentOutOfRangeException(nameof(BudgetGuarantee), "A guarantee is not negative.");
		if (BudgetWeight < 1)
			throw new ArgumentOutOfRangeException(nameof(BudgetWeight), "A weight is at least 1.");
		if (CircuitThreshold < 1)
			throw new ArgumentOutOfRangeException(nameof(CircuitThreshold), "The threshold is at least 1.");
		if (CircuitBackoff <= TimeSpan.Zero || CircuitBackoffMax < CircuitBackoff)
			throw new ArgumentOutOfRangeException(nameof(CircuitBackoff), "The backoff is positive and not more than its maximum.");
		if (FsyncInterval < TimeSpan.Zero || CheckpointInterval < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(CheckpointInterval), "Intervals are not negative.");
	}
}

/// <summary>What a spool counted since it was created. A snapshot.</summary>
public sealed class DiskSpoolStatistics
{
	/// <summary>The bytes the directory takes on disk, which <see cref="DiskSpoolOptions.MaxBytes"/> bounds.</summary>
	public long BytesOnDisk { get; internal set; }
	/// <summary>The memory the spool holds for batches that were appended and not leased yet, which are exported without a read from disk.</summary>
	public long HotBytes { get; internal set; }
	/// <summary>The segment files on disk.</summary>
	public int Segments { get; internal set; }
	/// <summary>The units of the shared budget this spool holds: its segments, and one it keeps ready. <c>0</c> without a budget.</summary>
	public long BudgetUnits { get; internal set; }
	/// <summary>The segments on disk that hold no unit of the budget: a restart found them while the budget had no free unit. They take units as soon as there are free ones, at the next append or when a segment is deleted.</summary>
	public int UnbudgetedSegments { get; internal set; }
	/// <summary>The records that were appended and have not reached an end.</summary>
	public long PendingRecords { get; internal set; }
	/// <summary>The batches that were written to disk.</summary>
	public long AppendedBatches { get; internal set; }
	/// <summary>The records of those batches.</summary>
	public long AppendedRecords { get; internal set; }
	/// <summary>The records that were found on disk by recovery.</summary>
	public long RecoveredRecords { get; internal set; }
	/// <summary>The records that were delivered.</summary>
	public long DoneRecords { get; internal set; }
	/// <summary>The records the server refused, which can never be accepted.</summary>
	public long RejectedRecords { get; internal set; }
	/// <summary>The records that ran out of retries.</summary>
	public long ExhaustedRecords { get; internal set; }
	/// <summary>The records of batches that were not persisted, because the spool was full or a write failed.</summary>
	public long NotDurableBatches { get; internal set; }
	/// <summary>The records of those batches.</summary>
	public long NotDurableRecords { get; internal set; }
	/// <summary>The records that were older than <see cref="DiskSpoolOptions.MaxAge"/> when their turn came.</summary>
	public long ExpiredRecords { get; internal set; }
	/// <summary>The records that <see cref="SpoolFullMode.DropOldest"/> took off the disk.</summary>
	public long EvictedRecords { get; internal set; }
	/// <summary>The bytes that recovery cut off the end of the last segment: a batch that was being written when the process died.</summary>
	public long TruncatedBytes { get; internal set; }
	/// <summary>The records that were put in the dead letter queue.</summary>
	public long DeadLetteredRecords { get; internal set; }
	/// <summary>The dead letters that the queue dropped to make room, the oldest first.</summary>
	public long DeadLettersDropped { get; internal set; }
	/// <summary>The batches that failed their checksum and were skipped.</summary>
	public long CorruptBatches { get; internal set; }
	/// <summary>The segments that were moved to the quarantine directory.</summary>
	public int QuarantinedSegments { get; internal set; }
	/// <summary>The reads, writes and deletes that failed with an IO error.</summary>
	public long WriteFailures { get; internal set; }
	/// <summary>The state of the reader circuit.</summary>
	public CircuitState Circuit { get; internal set; }
}

/// <summary>The state of the reader circuit.</summary>
public enum CircuitState
{
	/// <summary>Batches are leased as they come.</summary>
	Closed = 0,

	/// <summary>The server did not answer: nothing is leased, the backlog stays on disk.</summary>
	Open,

	/// <summary>One batch is let through to see whether the server is back.</summary>
	HalfOpen
}
