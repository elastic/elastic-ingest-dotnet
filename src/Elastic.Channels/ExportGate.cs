// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Channels;

/// <summary>
/// How many exports of one channel run at the same time, whichever front started them (the push loop or a pull run).
/// An export enters before it starts and exits when it ended; entering waits while as many run as the target allows.
/// The target is read at every check, so a target that went down holds new exports back until enough finished, and
/// <see cref="TargetChanged"/> wakes the waiters when it went up.
/// </summary>
internal sealed class ExportGate
{
	private readonly LockObject _lock = new();
	private readonly Func<int> _target;
	private readonly List<TaskCompletionSource<bool>> _waiters = [];
	private int _running;

	public ExportGate(Func<int> target) => _target = target;

	/// <summary>The exports that entered and did not exit.</summary>
	public int Running => Volatile.Read(ref _running);

	/// <summary>Waits until fewer exports run than the target allows, then counts this one. Pair with <see cref="Exit"/>.</summary>
	public async ValueTask EnterAsync(CancellationToken ct = default)
	{
		while (true)
		{
			TaskCompletionSource<bool> waiter;
			lock (_lock)
			{
				if (_running < Math.Max(1, _target()))
				{
					_running++;
					return;
				}
				waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				_waiters.Add(waiter);
			}

			using var registration = ct.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), waiter);
			try
			{
				await waiter.Task.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				lock (_lock)
					_waiters.Remove(waiter);
				throw;
			}
		}
	}

	/// <summary>An entered export ended.</summary>
	public void Exit()
	{
		lock (_lock)
		{
			_running--;
			WakeAll();
		}
	}

	/// <summary>The target changed, waiters check again.</summary>
	public void TargetChanged()
	{
		lock (_lock)
			WakeAll();
	}

	private void WakeAll()
	{
		if (_waiters.Count == 0)
			return;
		var waiters = _waiters.ToArray();
		_waiters.Clear();
		foreach (var w in waiters)
			w.TrySetResult(true);
	}
}
