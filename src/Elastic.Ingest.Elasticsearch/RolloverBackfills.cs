// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Linq;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>Where one rolled-over index is on its way to being the only index behind its write alias.</summary>
internal enum BackfillPhase
{
	/// <summary>Detected at the start: the new index is empty and the write alias still has the old index too.</summary>
	Pending,

	/// <summary>The old index is being reindexed into the new one.</summary>
	Backfilling,

	/// <summary>The backfill finished and the write alias moved off the old index. Final.</summary>
	Swapped
}

/// <summary>
/// The backfills of the indices a delta run rolled over, each in a <see cref="BackfillPhase"/>. They run one at a time in the order they were
/// detected, and documents are only accepted once every one of them has swapped. A backfill that was cancelled or failed is pending again, and
/// a restart detects the ones that did not swap again, because their alias still has both indices.
/// </summary>
internal sealed class RolloverBackfills
{
	private readonly LockObject _lock = new();
	private readonly List<(RolloverBackfillTask Task, BackfillPhase Phase)> _tasks = [];

	/// <summary>Replaces what was tracked by what a start detected: every one of them is pending.</summary>
	public void Detected(IEnumerable<RolloverBackfillTask> tasks)
	{
		// the caller may derive them from what is tracked now
		var detected = tasks.ToArray();
		lock (_lock)
		{
			_tasks.Clear();
			_tasks.AddRange(detected.Select(t => (t, BackfillPhase.Pending)));
		}
	}

	/// <summary>Whether a backfill is not swapped yet: documents are refused until none is.</summary>
	public bool WritesBlocked
	{
		get
		{
			lock (_lock)
				return _tasks.Exists(t => t.Phase != BackfillPhase.Swapped);
		}
	}

	/// <summary>The phase of a backfill. One that is not tracked any more has swapped.</summary>
	public BackfillPhase PhaseOf(RolloverBackfillTask task)
	{
		lock (_lock)
		{
			var i = _tasks.FindIndex(t => t.Task == task);
			return i < 0 ? BackfillPhase.Swapped : _tasks[i].Phase;
		}
	}

	/// <summary>The backfills that did not swap yet, in the order they run.</summary>
	public IReadOnlyList<RolloverBackfillTask> Unfinished
	{
		get
		{
			lock (_lock)
				return _tasks.Where(t => t.Phase != BackfillPhase.Swapped).Select(t => t.Task).ToArray();
		}
	}

	/// <summary>
	/// Takes the next backfill: the first pending one, and only when none is running. It is backfilling from then on, until it swapped or
	/// was abandoned. <c>null</c> when there is none to take.
	/// </summary>
	public RolloverBackfillTask? Begin()
	{
		lock (_lock)
		{
			if (_tasks.Exists(t => t.Phase == BackfillPhase.Backfilling))
				return null;
			var i = _tasks.FindIndex(t => t.Phase == BackfillPhase.Pending);
			if (i < 0)
				return null;
			_tasks[i] = (_tasks[i].Task, BackfillPhase.Backfilling);
			return _tasks[i].Task;
		}
	}

	/// <summary>The backfill finished and the write alias moved: it is final.</summary>
	public void Swapped(RolloverBackfillTask task) => Move(task, BackfillPhase.Backfilling, BackfillPhase.Swapped);

	/// <summary>The backfill was cancelled or failed: it is pending again, and the alias did not move.</summary>
	public void Abandon(RolloverBackfillTask task) => Move(task, BackfillPhase.Backfilling, BackfillPhase.Pending);

	private void Move(RolloverBackfillTask task, BackfillPhase from, BackfillPhase to)
	{
		lock (_lock)
		{
			var i = _tasks.FindIndex(t => t.Task == task && t.Phase == from);
			if (i >= 0)
				_tasks[i] = (task, to);
		}
	}
}
