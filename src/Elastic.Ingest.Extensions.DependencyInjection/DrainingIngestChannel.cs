// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>
/// The channel the container creates. Disposing a channel is not a flush, and the container disposes it at shutdown, so this one drains first:
/// it waits, up to a limit, for the documents it accepted to reach an end. What is still in flight after the limit is reported to
/// <c>ItemsAbandonedCallback</c>, as for any channel.
/// </summary>
internal sealed class DrainingIngestChannel<TDocument> : IngestChannel<TDocument> where TDocument : class
{
	private readonly TimeSpan _drainTimeout;
	private int _disposing;

	public DrainingIngestChannel(IngestChannelOptions<TDocument> options, TimeSpan drainTimeout) : base(options) => _drainTimeout = drainTimeout;

	public override void Dispose()
	{
		// the container disposes once; this is for a caller that disposes too
		if (System.Threading.Interlocked.Exchange(ref _disposing, 1) == 0 && _drainTimeout > TimeSpan.Zero)
		{
			try
			{
				// off the calling thread: a context that waits for this thread would never run the continuations of the drain
#pragma warning disable VSTHRD002 // Dispose is synchronous, and what it does not wait for is lost
				_ = Task.Run(async () => await WaitForDrainAsync(_drainTimeout).ConfigureAwait(false)).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
			}
			catch (Exception)
			{
				// a drain that fails must not keep the channel from being disposed: what is left is reported as abandoned
			}
		}
		base.Dispose();
	}
}
