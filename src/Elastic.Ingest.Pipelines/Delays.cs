// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Pipelines;

internal static class Delays
{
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
