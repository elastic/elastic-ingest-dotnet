// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// A fake clock that says when code under test has started waiting on it. A fake timer fires for the time that passes after it was created, so an
/// <see cref="FakeTimeProvider.Advance"/> that lands before the timer exists is spent on nothing and the wait that starts after it never ends.
/// Waiting on a wall-clock delay for "the code is waiting now" is that race; <see cref="WaitForTimersAsync"/> is not.
/// </summary>
public sealed class TimerAwareTimeProvider : FakeTimeProvider
{
	private readonly Lock _lock = new();
	private readonly List<(int Count, TaskCompletionSource<bool> Source)> _waiters = new();
	private int _created;

	/// <summary>Runs on the thread that creates a timer, before the timer exists. A test uses it to hold the creation back and force an interleaving.</summary>
	public Action BeforeCreateTimer { get; set; }

	/// <summary>The number of timers created through this clock.</summary>
	public int TimersCreated => Volatile.Read(ref _created);

	/// <inheritdoc />
	public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
	{
		BeforeCreateTimer?.Invoke();
		var timer = base.CreateTimer(callback, state, dueTime, period);
		List<TaskCompletionSource<bool>> ready = null;
		lock (_lock)
		{
			_created++;
			for (var i = _waiters.Count - 1; i >= 0; i--)
			{
				if (_waiters[i].Count > _created)
					continue;
				(ready ??= new List<TaskCompletionSource<bool>>()).Add(_waiters[i].Source);
				_waiters.RemoveAt(i);
			}
		}
		if (ready != null)
			foreach (var source in ready)
				_ = source.TrySetResult(true);
		return timer;
	}

	/// <summary>Completes when at least <paramref name="count"/> timers have been created, or throws when that takes longer than <paramref name="limit"/> of wall-clock time (a failing test, not a hang).</summary>
	public async Task WaitForTimersAsync(int count, TimeSpan? limit = null)
	{
		TaskCompletionSource<bool> source;
		lock (_lock)
		{
			if (_created >= count)
				return;
			source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			_waiters.Add((count, source));
		}
		var wait = limit ?? TimeSpan.FromSeconds(30);
		var finished = await Task.WhenAny(source.Task, Task.Delay(wait)).ConfigureAwait(false);
		if (finished != source.Task)
			throw new TimeoutException($"Expected {count} timers on the fake clock within {wait}, but {TimersCreated} were created.");
	}
}
