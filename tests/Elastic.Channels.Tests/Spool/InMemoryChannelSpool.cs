// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.Tests.Spool;

/// <summary>What a spool keeps between runs: the frames that were appended and have not reached an end, and what was dead lettered.</summary>
public sealed class InMemoryDisk
{
	internal readonly object Gate = new();
	internal readonly List<Frame> Frames = [];
	internal long NextSequence;

	public List<(long Sequence, RecordResult Result, byte[] Record)> DeadLetters { get; } = [];

	/// <summary>The ids of the records that reached an end, with how, in the order they ended. A record is in here once per time it ended.</summary>
	public List<(byte[] Record, RecordOutcome Outcome)> Ended { get; } = [];

	/// <summary>The number of frames that were appended, ended or not.</summary>
	public int FrameCount
	{
		get
		{
			lock (Gate)
				return Frames.Count;
		}
	}

	/// <summary>The number of records that were appended, ended or not.</summary>
	public int RecordCount
	{
		get
		{
			lock (Gate)
				return Frames.Sum(f => f.Ends.Length);
		}
	}

	public int Pending
	{
		get
		{
			lock (Gate)
				return Frames.Count(f => !f.Ended);
		}
	}

	internal sealed class Frame(long sequence, byte[] body, int[] ends)
	{
		public long Sequence { get; } = sequence;
		public byte[] Body { get; } = body;
		public int[] Ends { get; } = ends;
		public bool Leased { get; set; }
		public bool Ended { get; set; }
		public object[]? Hot { get; set; }
	}
}

/// <summary>
/// A spool that keeps its frames in an <see cref="InMemoryDisk"/>, so a second spool over the same disk is a restart of the process.
/// It copies the bytes of every batch, as a file would, and keeps the events of a batch only for the run that appended it.
/// </summary>
public sealed class InMemoryChannelSpool(InMemoryDisk disk) : IChannelSpool
{
	private TaskCompletionSource<bool> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private bool _addingComplete;
	private bool _disposed;

	/// <summary>The most records the spool takes in total, to test a full spool. <c>null</c> for no limit.</summary>
	public int? Capacity { get; init; }

	public int Appends { get; private set; }
	public int Leases { get; private set; }
	public int Releases { get; private set; }
	public int Completions { get; private set; }
	public bool FlushCalled { get; private set; }
	public bool Disposed => _disposed;

	/// <summary>Leases that were requested as a probe, and with one attempt.</summary>
	public Func<int, (bool Probe, int? MaxAttempts)>? LeasePolicy { get; init; }

	/// <summary>A recovery that does not finish until this task does, to test a channel that is completed while its spool recovers.</summary>
	public Task? RecoveryGate { get; init; }

	public async ValueTask<SpoolRecovery> RecoverAsync(CancellationToken ctx)
	{
		if (RecoveryGate is { } gate)
			await gate.WaitAsync(ctx).ConfigureAwait(false);
		lock (disk.Gate)
		{
			foreach (var frame in disk.Frames)
			{
				frame.Leased = false;
				frame.Hot = null;
			}
			var open = disk.Frames.Where(f => !f.Ended).ToArray();
			return new SpoolRecovery(open.Sum(f => f.Ends.Length), open.Length);
		}
	}

	public ValueTask<SpoolAppend> AppendAsync(RecordBatch batch, CancellationToken ctx)
	{
		lock (disk.Gate)
		{
			var records = batch.Count;
			if (Capacity is { } capacity && disk.Frames.Where(f => !f.Ended).Sum(f => f.Ends.Length) + records > capacity)
				return new ValueTask<SpoolAppend>(SpoolAppend.NotDurable);
			var frame = new InMemoryDisk.Frame(disk.NextSequence++, BuffersExtensions.ToArray(batch.Body), batch.Ends.ToArray()) { Hot = batch.Events };
			disk.Frames.Add(frame);
			Appends++;
			batch.Start = new SpoolPosition(frame.Sequence, 0);
			batch.End = new SpoolPosition(frame.Sequence, frame.Body.Length);
			batch.Dispose();
		}
		Signal();
		return new ValueTask<SpoolAppend>(SpoolAppend.Appended);
	}

	private int _leasesDisposed;

	/// <summary>The leased batches whose memory was given back, as the pooled memory of a disk spool is.</summary>
	public int LeasesDisposed => Volatile.Read(ref _leasesDisposed);

	private sealed class LeaseMemory(InMemoryChannelSpool spool) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
				_ = Interlocked.Increment(ref spool._leasesDisposed);
		}
	}

	public async ValueTask<SpoolLease?> LeaseAsync(CancellationToken ctx)
	{
		while (true)
		{
			Task wait;
			lock (disk.Gate)
			{
				var next = disk.Frames.FirstOrDefault(f => !f.Ended && !f.Leased);
				if (next is not null)
				{
					next.Leased = true;
					var number = ++Leases;
					var policy = LeasePolicy?.Invoke(number) ?? (false, null);
					var batch = new RecordBatch(new ReadOnlySequence<byte>(next.Body), next.Ends, next.Hot, new LeaseMemory(this))
					{
						Start = new SpoolPosition(next.Sequence, 0),
						End = new SpoolPosition(next.Sequence, next.Body.Length)
					};
					return new SpoolLease(batch, policy.Item1, policy.Item2);
				}
				if (_addingComplete && disk.Frames.All(f => f.Ended))
					return null;
				wait = _changed.Task;
			}
			await wait.WaitAsync(ctx).ConfigureAwait(false);
		}
	}

	public void Complete(SpoolLease lease, IReadOnlyList<RecordResult> results, bool requestFailed)
	{
		lock (disk.Gate)
		{
			if (_disposed)
				return;
			var frame = disk.Frames.Single(f => f.Sequence == lease.Batch.Start.Segment);
			if (!frame.Leased || frame.Ended)
				throw new InvalidOperationException("A lease is completed once.");
			if (results.Count != frame.Ends.Length)
				throw new InvalidOperationException("One result for every record.");
			var from = 0;
			for (var i = 0; i < results.Count; i++)
			{
				var record = frame.Body.AsSpan(from, frame.Ends[i] - from).ToArray();
				from = frame.Ends[i];
				if (results[i].Outcome is RecordOutcome.Pending or RecordOutcome.Retry)
					throw new InvalidOperationException($"A record of a completed lease has an end, not {results[i].Outcome}.");
				if (results[i].Outcome is RecordOutcome.Reject or RecordOutcome.Exhausted)
					disk.DeadLetters.Add((frame.Sequence, results[i], record));
				disk.Ended.Add((record, results[i].Outcome));
			}
			frame.Ended = true;
			Completions++;
		}
		Signal();
	}

	public void Release(SpoolLease lease, bool requestFailed)
	{
		lock (disk.Gate)
		{
			if (_disposed)
				return;
			var frame = disk.Frames.Single(f => f.Sequence == lease.Batch.Start.Segment);
			frame.Leased = false;
			Releases++;
		}
		Signal();
	}

	public void CompleteAdding()
	{
		lock (disk.Gate)
			_addingComplete = true;
		Signal();
	}

	public ValueTask FlushAsync(CancellationToken ctx)
	{
		FlushCalled = true;
		return default;
	}

	public void Dispose()
	{
		lock (disk.Gate)
			_disposed = true;
		Signal();
	}

	private void Signal()
	{
		TaskCompletionSource<bool> old;
		lock (disk.Gate)
		{
			old = _changed;
			_changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		}
		old.TrySetResult(true);
	}
}
