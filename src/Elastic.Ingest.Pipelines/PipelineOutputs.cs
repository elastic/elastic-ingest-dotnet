// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// Where the processed batches of a pipeline go. The write completes when the output has taken the batch: for a channel, when every event is in its inbound buffer.
/// That completion is the pipeline's backpressure. A channel with a spool makes the batch durable when it flushes it, not when it takes the event.
/// </summary>
/// <typeparam name="T">The event.</typeparam>
public interface IPipelineOutput<T> : IDisposable
{
	/// <summary>Takes a batch. Completes synchronously when the output has room.</summary>
	ValueTask WriteBatchAsync(IReadOnlyList<T> batch, CancellationToken ctx);

	/// <summary>Starts what runs in the background. An output that is a channel runs nothing until it is written to.</summary>
	void Start();

	/// <summary>Lets what the output holds in memory reach its end, as far as it can within <paramref name="ctx"/>.</summary>
	Task DrainAsync(CancellationToken ctx);
}

/// <summary>An output that writes to a channel, or to anything that is a <see cref="ChannelWriter{T}"/>.</summary>
/// <typeparam name="T">The event.</typeparam>
/// <param name="writer">Where the events go.</param>
/// <param name="drain">Waits for what the channel holds to be exported, as <c>WaitForDrainAsync</c> of a buffered channel does.</param>
/// <param name="owner">Disposed with the output.</param>
public sealed class DirectOutput<T>(
	ChannelWriter<T> writer,
	Func<CancellationToken, ValueTask<bool>>? drain = null,
	IDisposable? owner = null
) : IPipelineOutput<T> where T : class
{
	/// <inheritdoc />
	public ValueTask WriteBatchAsync(IReadOnlyList<T> batch, CancellationToken ctx)
	{
		// the common case: every event is taken at once, and nothing is awaited
		for (var i = 0; i < batch.Count; i++)
			if (!writer.TryWrite(batch[i]))
				return WriteRestAsync(batch, i, ctx);
		return default;
	}

	private async ValueTask WriteRestAsync(IReadOnlyList<T> batch, int from, CancellationToken ctx)
	{
		for (var i = from; i < batch.Count; i++)
		{
			while (!writer.TryWrite(batch[i]))
				if (!await writer.WaitToWriteAsync(ctx).ConfigureAwait(false))
					throw new ChannelClosedException();
		}
	}

	/// <inheritdoc />
	public void Start()
	{ }

	/// <inheritdoc />
	public async Task DrainAsync(CancellationToken ctx)
	{
		if (drain is not null)
			_ = await drain(ctx).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public void Dispose() => owner?.Dispose();
}
