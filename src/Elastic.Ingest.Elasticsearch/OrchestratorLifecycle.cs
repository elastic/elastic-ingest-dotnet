// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// Where a sync orchestrator is in its life: it is started once, a start that failed is final, and a completion that succeeded is final.
/// Disposing ends it from any state and is tracked beside the state, see <see cref="OrchestratorLifecycle.IsDisposed"/>.
/// </summary>
internal enum OrchestratorState
{
	NotStarted,
	Starting,
	Started,
	/// <summary>Starting threw. The channels it had created are gone, so there is nothing to write to or complete.</summary>
	Failed,
	/// <summary>A completion runs. A second one, or one that overlaps, throws. It ends in Started when it returned false or threw, so a drain that timed out can be retried.</summary>
	Completing,
	/// <summary>A completion succeeded: the aliases moved and the old documents are gone. The documents of the run are final, completing again throws.</summary>
	Completed
}

/// <summary>
/// The start-up of a sync orchestrator as explicit states. It used to be implied by which channel fields were null, and a start that
/// failed halfway left some of them set: writes then hit a null secondary channel, and a second StartAsync leaked the first channels.
/// </summary>
internal sealed class OrchestratorLifecycle
{
	private int _state;

	public OrchestratorState State => (OrchestratorState)Volatile.Read(ref _state);

	/// <summary>NotStarted to Starting, once. A second start, or a start while one runs, throws.</summary>
	public void BeginStart()
	{
		if (Interlocked.CompareExchange(ref _state, (int)OrchestratorState.Starting, (int)OrchestratorState.NotStarted) != (int)OrchestratorState.NotStarted)
			throw new InvalidOperationException("StartAsync was already called on this orchestrator. Create a new orchestrator to start again.");
	}

	private int _disposed;

	/// <summary>Dispose was called. Writes keep answering as the closed channels do, completing throws.</summary>
	public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

	public void MarkDisposed() => Volatile.Write(ref _disposed, 1);

	/// <summary>Started to Completing. Completing before the start, after a failed start, again, at the same time, or after dispose throws.</summary>
	public void BeginComplete(string owner)
	{
#pragma warning disable CA1513 // ObjectDisposedException.ThrowIf does not exist on netstandard2.0 and 2.1
		if (IsDisposed)
			throw new ObjectDisposedException(owner);
#pragma warning restore CA1513
		if (Interlocked.CompareExchange(ref _state, (int)OrchestratorState.Completing, (int)OrchestratorState.Started) == (int)OrchestratorState.Started)
			return;
		switch (State)
		{
			case OrchestratorState.Completing:
				throw new InvalidOperationException("CompleteAsync is already running on this orchestrator.");
			case OrchestratorState.Completed:
				throw new InvalidOperationException(
					"CompleteAsync already succeeded on this orchestrator: the aliases moved and the old documents were deleted. Create a new orchestrator for another run."
				);
			default:
				EnsureStarted();
				break;
		}
	}

	/// <summary>Completing to Completed when it succeeded, back to Started when it did not.</summary>
	public void EndComplete(bool completed) => Volatile.Write(ref _state, (int)(completed ? OrchestratorState.Completed : OrchestratorState.Started));

	public void MarkStarted() => Volatile.Write(ref _state, (int)OrchestratorState.Started);

	public void MarkFailed() => Volatile.Write(ref _state, (int)OrchestratorState.Failed);

	public void EnsureStarted()
	{
		switch (State)
		{
			case OrchestratorState.Started:
			case OrchestratorState.Completing:
			case OrchestratorState.Completed:
				return;
			case OrchestratorState.Failed:
				throw new InvalidOperationException("StartAsync failed, so there is nothing to write to or complete. Create a new orchestrator.");
			default:
				throw new InvalidOperationException("Call StartAsync before writing or completing.");
		}
	}
}
