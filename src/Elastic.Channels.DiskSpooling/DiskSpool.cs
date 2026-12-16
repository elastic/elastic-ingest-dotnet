// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Diagnostics.Metrics;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// A durable spool for any channel that supports records: a batch is written to a segment file before it is exported, and
/// leaves the disk once every record of it has reached an end. After a crash or a restart <see cref="RecoverAsync"/> finds what
/// was not finished, and the channel sends it as it was written. Delivery is at least once: records that ended after the last
/// checkpoint can be sent again.
/// </summary>
/// <remarks>
/// <para>Every piece of state has one owner and one lock. The frames that are not finished are a list in order of writing, each
/// Appended, Leased or Ended; the commit cursor is the start of the first frame that is not Ended; the checkpoint is the commit
/// cursor as it is on disk; a segment is deleted only when it is closed, all of its frames ended, and the checkpoint on disk is
/// past it. The design page, <c>docs/architecture/disk-spool.md</c>, has the machines.</para>
/// </remarks>
public sealed partial class DiskSpool : IChannelSpool
{
	private readonly DiskSpoolOptions _options;
	private readonly IFileSystem _fs;
	private readonly TimeProvider _time;
	private readonly object _gate = new();
	private readonly LinkedList<Frame> _frames = new();
	private readonly Dictionary<SpoolPosition, LinkedListNode<Frame>> _byPosition = new();
	private readonly SortedDictionary<long, Segment> _segments = new();
	private readonly ReaderCircuit _circuit;
	private readonly DiskSpoolStatistics _stats = new();
	private readonly string _segmentsDirectory;
	private readonly string _quarantineDirectory;
	private readonly string _checkpointPath;
	private readonly string _lockPath;
	private readonly long _mainMaxBytes;
	private readonly DiskSpool? _deadLetterSpool;
	private readonly GuaranteedBudget.Registration? _registration;

	private TaskCompletionSource<bool> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private Stream? _lock;
	private Segment? _active;
	private SpoolPosition _head;
	private SpoolPosition _checkpointed;
	private ulong _generation;
	private long _lastCheckpointTicks;
	private long _lastSyncTicks;
	private long _nextSequence = 1;
	private bool _recovered;
	private bool _addingComplete;
	private bool _disposed;
	private bool _needsUnit;
	private bool _unsynced;
	private long _hotBytes;
	private Meter? _meter;
	private ITimer? _syncTimer;
	private GuaranteedBudget.Lease? _spare;

	/// <summary>Creates a spool. Nothing is touched on disk until <see cref="RecoverAsync"/>, which the channel calls.</summary>
	public DiskSpool(DiskSpoolOptions options) : this(options, true)
	{ }

	private DiskSpool(DiskSpoolOptions options, bool publishMetrics)
	{
		options.Validate();
		_options = options;
		_fs = options.FileSystem;
		_time = options.TimeProvider;
		_circuit = new ReaderCircuit(options.CircuitThreshold, options.CircuitBackoff, options.CircuitBackoffMax);
		_segmentsDirectory = _fs.Path.Combine(options.Directory, "segments");
		_quarantineDirectory = _fs.Path.Combine(options.Directory, "quarantine");
		_checkpointPath = _fs.Path.Combine(options.Directory, "checkpoint");
		_lockPath = _fs.Path.Combine(options.Directory, ".lock");
		_mainMaxBytes = options.MaxBytes - options.EffectiveDeadLetterMaxBytes;
		if (publishMetrics)
			_meter = CreateMeter();
		if (options.Budget is { } budget)
			_registration = budget.Register(options.BudgetGuarantee, options.BudgetWeight, options.FullMode == SpoolFullMode.DropOldest ? GiveUnitsBack : null);
		if (options.DeadLetterOn != DeadLetterReason.None)
		{
			// the queue is a spool of its own, in dlq/: the same recovery, checkpoint, rollover and bounds, and it never waits
			var limit = options.EffectiveDeadLetterMaxBytes;
			_deadLetterSpool = new DiskSpool(
				new DiskSpoolOptions
				{
					Directory = _fs.Path.Combine(options.Directory, "dlq"),
					FileSystem = options.FileSystem,
					TimeProvider = options.TimeProvider,
					SegmentMaxBytes = Math.Max(1024, Math.Min(options.SegmentMaxBytes, limit / 2)),
					MaxBytes = limit,
					FullMode = SpoolFullMode.DropOldest,
					Durability = SpoolDurability.FsyncPerBatch,
					CheckpointInterval = TimeSpan.Zero,
					DeadLetterOn = DeadLetterReason.None,
					HotCacheMaxBytes = 0
				},
				false
			);
			DeadLetters = new DeadLetterStore(this, _deadLetterSpool);
		}
	}

	/// <summary>The dead letter queue, or <c>null</c> when <see cref="DiskSpoolOptions.DeadLetterOn"/> is none. It is usable once the spool recovered.</summary>
	public DeadLetterStore? DeadLetters { get; }

	/// <summary>Creates a spool and recovers it: the directory is locked and what a former run left is found, before this returns. For a host that drives the spool itself.</summary>
	public static DiskSpool Open(DiskSpoolOptions options)
	{
		var spool = new DiskSpool(options);
		try
		{
			spool.Recover(CancellationToken.None);
		}
		catch
		{
			spool.Dispose();
			throw;
		}
		return spool;
	}

	/// <summary>The same as <see cref="CompleteAdding"/>: the writer is done, and the reader is told when everything ended.</summary>
	public void CompleteWriting() => CompleteAdding();

	/// <summary>The records that were appended in this run.</summary>
	public long RecordsAppended => Statistics.AppendedRecords;

	/// <summary>The records that did not get on disk (<see cref="SpoolAppend.NotDurable"/>) or were evicted from it, in this run.</summary>
	public long DroppedRecords
	{
		get
		{
			lock (_gate)
				return _stats.NotDurableRecords + _stats.EvictedRecords;
		}
	}

	/// <summary>The batches that failed their checksum and were skipped.</summary>
	public long CorruptFrames => Statistics.CorruptBatches;

	/// <summary>The batches that are leased and have not ended.</summary>
	public int InFlightFrames
	{
		get
		{
			lock (_gate)
			{
				var n = 0;
				foreach (var frame in _frames)
					if (frame.State == FrameState.Leased)
						n++;
				return n;
			}
		}
	}

	/// <summary>The segment files on disk.</summary>
	public int SegmentCount => Statistics.Segments;

	/// <summary>The commit cursor: every batch before it reached an end.</summary>
	public SpoolPosition Committed => Commit;

	/// <summary>What the spool counted since it was created.</summary>
	public DiskSpoolStatistics Statistics
	{
		get
		{
			lock (_gate)
				return Snapshot();
		}
	}

	/// <summary>The commit cursor: everything before it reached an end. For tests and diagnostics.</summary>
	internal SpoolPosition Commit
	{
		get
		{
			lock (_gate)
				return CommitCursor();
		}
	}

	/// <summary>The commit cursor as it is on disk.</summary>
	internal SpoolPosition Checkpointed
	{
		get
		{
			lock (_gate)
				return _checkpointed;
		}
	}

	internal SpoolPosition Head
	{
		get
		{
			lock (_gate)
				return _head;
		}
	}

	private sealed class Frame(long segment, long offset, int length, int count)
	{
		public SpoolPosition Start { get; } = new(segment, offset);
		public SpoolPosition End { get; } = new(segment, offset + length);
		public int Length { get; } = length;
		public int Count { get; } = count;
		public long Ticks { get; set; }
		public FrameState State { get; set; }
		public RecordBatch? Hot { get; set; }
	}

	private enum FrameState
	{
		Appended,
		Leased,
		Ended
	}

	private sealed class Segment(long sequence, string path)
	{
		public long Sequence { get; } = sequence;
		public string Path { get; } = path;
		public long Size { get; set; }
		/// <summary>Where the first frame starts: the header and the target.</summary>
		public long DataStart { get; set; } = SpoolFormat.HeaderSize;
		/// <summary>Where the records of this segment are sent, or empty for the destination of the channel.</summary>
		public string Target { get; set; } = "";
		public bool Closed { get; set; }
		public int Frames { get; set; }
		public Stream? Writer { get; set; }
		public GuaranteedBudget.Lease? Unit { get; set; }
	}

	private DiskSpoolStatistics Snapshot()
	{
		long bytes = SpoolFormat.CheckpointSlotSize * 2;
		foreach (var segment in _segments.Values)
			bytes += segment.Size;
		long pending = 0;
		foreach (var frame in _frames)
			if (frame.State != FrameState.Ended)
				pending += frame.Count;
		return new DiskSpoolStatistics
		{
			BytesOnDisk = bytes + (_deadLetterSpool?.Statistics.BytesOnDisk ?? 0),
			DeadLetteredRecords = _stats.DeadLetteredRecords,
			DeadLettersDropped = _deadLetterSpool?.Statistics.EvictedRecords ?? 0,
			Segments = _segments.Count,
			HotBytes = _hotBytes,
			BudgetUnits = _registration?.HeldUnits ?? 0,
			UnbudgetedSegments = _registration is null ? 0 : _segments.Values.Count(s => s.Unit is null),
			PendingRecords = pending,
			AppendedBatches = _stats.AppendedBatches,
			AppendedRecords = _stats.AppendedRecords,
			RecoveredRecords = _stats.RecoveredRecords,
			DoneRecords = _stats.DoneRecords,
			RejectedRecords = _stats.RejectedRecords,
			ExhaustedRecords = _stats.ExhaustedRecords,
			NotDurableBatches = _stats.NotDurableBatches,
			NotDurableRecords = _stats.NotDurableRecords,
			EvictedRecords = _stats.EvictedRecords,
			ExpiredRecords = _stats.ExpiredRecords,
			TruncatedBytes = _stats.TruncatedBytes,
			CorruptBatches = _stats.CorruptBatches,
			QuarantinedSegments = _stats.QuarantinedSegments,
			WriteFailures = _stats.WriteFailures,
			Circuit = _circuit.State
		};
	}

	private SpoolPosition CommitCursor() => _frames.First is { } first ? first.Value.Start : _head;

	private DateTimeOffset Now => _time.GetUtcNow();

	private void Signal()
	{
		TaskCompletionSource<bool> old;
		lock (_gate)
		{
			old = _changed;
			_changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		}
		old.TrySetResult(true);
	}

#pragma warning disable CA1513 // ObjectDisposedException.ThrowIf does not exist on every target
	private void ThrowIfDisposed()
	{
		if (_disposed)
			throw new ObjectDisposedException(nameof(DiskSpool));
	}
#pragma warning restore CA1513

	/// <summary>No more batches are appended: once everything ended, <see cref="LeaseAsync"/> returns <c>null</c>.</summary>
	public void CompleteAdding()
	{
		lock (_gate)
			_addingComplete = true;
		Signal();
	}

	/// <summary>Writes what is buffered to the device, and the checkpoint.</summary>
	public ValueTask FlushAsync(CancellationToken ctx)
	{
		lock (_gate)
		{
			if (_disposed || !_recovered)
				return default;
			try
			{
				_active?.Writer?.Flush();
				SyncActive();
				_unsynced = false;
				WriteCheckpoint(force: true);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				_stats.WriteFailures++;
			}
		}
		return default;
	}

	/// <summary>Writes the final checkpoint and lets go of the directory. Nothing is deleted: the next run continues where this one stopped.</summary>
	public void Dispose()
	{
		lock (_gate)
		{
			if (_disposed)
				return;
			if (_recovered)
			{
				try
				{
					SyncActive();
					WriteCheckpoint(force: true);
				}
				catch (Exception e) when (e is IOException or UnauthorizedAccessException)
				{
					_stats.WriteFailures++;
				}
			}
			_disposed = true;
			foreach (var frame in _frames)
				DropHot(frame);
			_deadLetterSpool?.Dispose();
			foreach (var segment in _segments.Values)
			{
				CloseWriter(segment);
				segment.Unit?.Dispose();
				segment.Unit = null;
			}
			_spare?.Dispose();
			_spare = null;
			_syncTimer?.Dispose();
			_syncTimer = null;
			_meter?.Dispose();
			_meter = null;
			_registration?.Dispose();
			_lock?.Dispose();
			_lock = null;
		}
		Signal();
	}

	private void CloseWriter(Segment segment)
	{
		try
		{
			segment.Writer?.Dispose();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException)
		{
			_stats.WriteFailures++;
		}
		segment.Writer = null;
	}
}
