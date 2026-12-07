// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Elastic.Channels;

/// <summary>
/// Turns a run that reports through a callback into an <see cref="IAsyncEnumerable{T}"/>: every update the run reports is yielded in order,
/// the last one is what the run returns. The run starts on the first <c>MoveNextAsync</c>.
/// <para>The queue is unbounded on purpose: a callback never waits for the consumer, so a slow consumer delays nothing but itself.
/// Updates are small and one per settled batch, so it holds at most the batches of the run.</para>
/// <para>Disposing or cancelling the enumeration cancels the run and awaits it. A fault of the run is thrown once the updates
/// reported before it have been read.</para>
/// </summary>
internal static class UpdateStream
{
	public static async IAsyncEnumerable<T> RunAsync<T>(
		Func<Action<T>, CancellationToken, Task<T>> run,
		[EnumeratorCancellation] CancellationToken ct = default
	)
	{
		var queue = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
		{
			SingleReader = true,
			SingleWriter = false
		});
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		var task = Task.Run(
			async () =>
			{
				try
				{
					var last = await run(update => queue.Writer.TryWrite(update), cts.Token).ConfigureAwait(false);
					queue.Writer.TryWrite(last);
					queue.Writer.TryComplete();
				}
				catch (Exception e)
				{
					queue.Writer.TryComplete(e);
				}
			},
			CancellationToken.None
		);

		try
		{
			await foreach (var update in queue.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
				yield return update;
		}
		finally
		{
			// a consumer that stops early stops the run, and nothing outlives the enumeration
#pragma warning disable VSTHRD103 // CancelAsync does not exist on the netstandard targets, and nothing registered on this token blocks
			cts.Cancel();
#pragma warning restore VSTHRD103
			try
			{
				await task.ConfigureAwait(false);
			}
			catch (OperationCanceledException) { }
		}
	}
}
