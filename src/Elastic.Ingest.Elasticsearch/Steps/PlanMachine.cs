// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Threading;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>Where a plan is in its run.</summary>
internal enum PlanPhase
{
	Ready,
	Running,
	Completed,
	Failed,
	Cancelled
}

/// <summary>
/// The run of a plan as a state machine, apart from what the steps do: ready, then running step by step, then completed, failed at a step or
/// cancelled. A phase that ended is final, a step runs at most once, and nothing runs after a failure.
/// </summary>
internal sealed class PlanMachine(int total)
{
	private readonly LockObject _lock = new();
	private PlanPhase _phase = PlanPhase.Ready;
	private int _index;

	public int Total { get; } = total >= 0 ? total : throw new ArgumentOutOfRangeException(nameof(total));

	public PlanPhase Phase
	{
		get
		{
			lock (_lock)
				return _phase;
		}
	}

	/// <summary>The step that runs, failed or was running when the run was cancelled; the number of steps once completed.</summary>
	public int Index
	{
		get
		{
			lock (_lock)
				return _index;
		}
	}

	public void Begin()
	{
		lock (_lock)
		{
			if (_phase != PlanPhase.Ready)
				throw new InvalidOperationException("A plan runs once.");
			_phase = Total == 0 ? PlanPhase.Completed : PlanPhase.Running;
		}
	}

	/// <summary>The running step succeeded or skipped: the next one runs, or the plan is completed.</summary>
	public void StepEnded()
	{
		lock (_lock)
		{
			RequireRunning();
			_index++;
			if (_index == Total)
				_phase = PlanPhase.Completed;
		}
	}

	/// <summary>The running step failed: the plan is failed at it and no step runs after it.</summary>
	public void StepFailed()
	{
		lock (_lock)
		{
			RequireRunning();
			_phase = PlanPhase.Failed;
		}
	}

	/// <summary>Cancels a plan that has not ended. A plan that ended stays as it ended.</summary>
	public void Cancel()
	{
		lock (_lock)
		{
			if (_phase is PlanPhase.Ready or PlanPhase.Running)
				_phase = PlanPhase.Cancelled;
		}
	}

	private void RequireRunning()
	{
		if (_phase != PlanPhase.Running)
			throw new InvalidOperationException($"No step is running: the plan is {_phase}.");
	}
}
