// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// The processing time a priority class may use, as a token bucket on the clock of the host: <c>cores</c> seconds of processing a second, with up to
/// <c>burst</c> of it saved for later. A batch is debited the time its processor took, and the next batch waits only when the class is in debt: a debt of
/// <c>d</c> seconds is paid back in <c>d / cores</c> seconds. No timer runs while the class is within its share, so an idle host pays nothing.
/// </summary>
/// <remarks>
/// It is a limit on the processors' time, measured as elapsed time inside them: a processor that blocks on something other than the CPU is debited for the
/// wait. Nothing in-process can cap a thread's CPU, so this is cooperative; the hard limit is the container's.
/// </remarks>
internal sealed class CpuBudget
{
	private readonly object _gate = new();
	private readonly double _cores;
	private readonly double _capacity;
	private readonly TimeProvider _time;
	private double _tokens;
	private long _last;

	public CpuBudget(double cores, TimeSpan burst, TimeProvider time)
	{
		_cores = cores;
		_capacity = cores * burst.TotalSeconds;
		_time = time;
		_tokens = _capacity;
		_last = time.GetTimestamp();
	}

	/// <summary>How long until the class is out of debt: zero when it is within its share.</summary>
	public TimeSpan Delay()
	{
		lock (_gate)
		{
			Refill();
			return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _cores);
		}
	}

	/// <summary>Takes the time a batch used out of the class's share. It may put the class in debt.</summary>
	public void Debit(TimeSpan cost)
	{
		lock (_gate)
		{
			Refill();
			_tokens -= cost.TotalSeconds;
		}
	}

	private void Refill()
	{
		var now = _time.GetTimestamp();
		var elapsed = (double)(now - _last) / _time.TimestampFrequency;
		_last = now;
		_tokens = Math.Min(_capacity, _tokens + elapsed * _cores);
	}

	/// <summary>Waits on <paramref name="time"/>. The same on every target: <c>Task.Delay</c> with a provider only exists on net8.0 and later.</summary>
	public static async Task DelayAsync(TimeProvider time, TimeSpan delay, CancellationToken ctx)
	{
		ctx.ThrowIfCancellationRequested();
		if (delay <= TimeSpan.Zero)
			return;
		var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var timer = time.CreateTimer(
			static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
			completion,
			delay,
			Timeout.InfiniteTimeSpan
		);
		using var registration = ctx.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), completion);
#pragma warning disable VSTHRD003 // the task is the completion source this method owns
		await completion.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
	}
}
