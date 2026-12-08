// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch;

internal enum BootstrapGateState
{
	/// <summary>Nothing has asked for the bootstrap yet, or the last attempt failed.</summary>
	NotBootstrapped,

	/// <summary>One export is running the bootstrap, the others wait for it.</summary>
	Bootstrapping,

	/// <summary>The bootstrap is done. Final.</summary>
	Ready
}

/// <summary>What an export that arrives at the gate does.</summary>
internal enum BootstrapGateRole
{
	/// <summary>It runs the bootstrap.</summary>
	Run,

	/// <summary>It waits for the bootstrap another export runs.</summary>
	Wait,

	/// <summary>The bootstrap is done: it exports.</summary>
	Proceed
}

/// <summary>
/// The gate in front of the first export of a channel that bootstraps itself. The first export to arrive runs the bootstrap, the ones that
/// arrive meanwhile wait for it, and none of them exports before it succeeded. A bootstrap that fails opens the gate for the next try: the
/// exports that were waiting fail with it, and so reject their items, instead of writing to an index nobody prepared. A bootstrap that
/// somebody else ran successfully (<see cref="ExplicitlyBootstrapped"/>) opens the gate for good, whatever the gate was doing.
/// </summary>
internal sealed class BootstrapGate
{
	private readonly LockObject _lock = new();
	private BootstrapGateState _state = BootstrapGateState.NotBootstrapped;
	private TaskCompletionSource<bool>? _run;

	public BootstrapGateState State
	{
		get
		{
			lock (_lock)
				return _state;
		}
	}

	/// <summary>Takes a place at the gate. A <see cref="BootstrapGateRole.Wait"/> carries the task of the bootstrap it waits for.</summary>
	internal BootstrapGateRole Begin(out Task? pending)
	{
		lock (_lock)
		{
			switch (_state)
			{
				case BootstrapGateState.NotBootstrapped:
					_state = BootstrapGateState.Bootstrapping;
					_run = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					pending = null;
					return BootstrapGateRole.Run;
				case BootstrapGateState.Bootstrapping:
					pending = _run!.Task;
					return BootstrapGateRole.Wait;
				default:
					pending = null;
					return BootstrapGateRole.Proceed;
			}
		}
	}

	/// <summary>The bootstrap that was running succeeded: the gate is open for good.</summary>
	internal void Succeeded()
	{
		lock (_lock)
		{
			_state = BootstrapGateState.Ready;
			_ = _run?.TrySetResult(true);
		}
	}

	/// <summary>
	/// A bootstrap that the caller ran succeeded: the gate is open for good, and the exports that wait for the bootstrap of another go ahead,
	/// since every step of it is done. A bootstrap of the gate that ends after this changes nothing.
	/// </summary>
	internal void ExplicitlyBootstrapped() => Succeeded();

	/// <summary>The bootstrap that was running failed: the ones waiting fail with it, and the next export runs it again. A gate that is open stays open.</summary>
	internal void Failed(Exception exception)
	{
		lock (_lock)
		{
			if (_state == BootstrapGateState.Ready)
				return;
			_state = BootstrapGateState.NotBootstrapped;
			_ = _run?.TrySetException(exception);
		}
	}

	/// <summary>Returns when the bootstrap is done, running it when this is the export that arrives first.</summary>
	/// <param name="bootstrap">The bootstrap. It throws when it failed.</param>
	/// <param name="ctx">Passed to the bootstrap when this export runs it.</param>
	public async Task EnsureAsync(Func<CancellationToken, Task> bootstrap, CancellationToken ctx)
	{
		switch (Begin(out var pending))
		{
			case BootstrapGateRole.Proceed:
				return;
			case BootstrapGateRole.Wait:
				await pending!.ConfigureAwait(false);
				return;
			default:
				try
				{
					await bootstrap(ctx).ConfigureAwait(false);
				}
				catch (Exception e)
				{
					Failed(e);
					throw;
				}
				Succeeded();
				return;
		}
	}
}
