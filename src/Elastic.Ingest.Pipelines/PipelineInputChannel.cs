// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Pipelines;

/// <summary>The response of an input channel: a batch does not answer, it is handed on.</summary>
public sealed class PipelineResponse;

/// <summary>The options of an input channel.</summary>
/// <typeparam name="TIn">The event.</typeparam>
public sealed class PipelineInputOptions<TIn> : ChannelOptionsBase<TIn, PipelineResponse>;

/// <summary>
/// What batches single events for a pipeline. It is a <see cref="BufferedChannelBase{TChannelOptions,TEvent,TResponse}"/> whose export is the pipeline's
/// processing, so it batches by count, size and age as every channel does, and when nothing is written there is nothing running. A pipeline only creates it
/// when the first single event is written: a pipeline that is written to in batches has no input channel.
/// </summary>
/// <typeparam name="TIn">What is written.</typeparam>
/// <typeparam name="TOut">What the outputs take.</typeparam>
public sealed class PipelineInputChannel<TIn, TOut> : BufferedChannelBase<PipelineInputOptions<TIn>, TIn, PipelineResponse> where TIn : class where TOut : class
{
	private static readonly PipelineResponse Done = new();

	private readonly PipelineCore<TIn, TOut> _core;

	internal PipelineInputChannel(PipelineInputOptions<TIn> options, PipelineCore<TIn, TOut> core) : base(options) => _core = core;

	/// <inheritdoc />
	public override bool TryWrite(TIn item)
	{
		if (_core.Admission is not { } admission)
			return base.TryWrite(item);
		// no room in the memory budget is answered as a full buffer is: false
		if (!admission.TryAdmit(item))
			return false;
		if (base.TryWrite(item))
			return true;
		admission.Release(item);
		return false;
	}

	/// <inheritdoc />
	public override async Task<bool> WaitToWriteAsync(TIn item, CancellationToken ctx = default)
	{
		if (_core.Admission is not { } admission)
			return await base.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
		ctx = ctx == default ? TokenSource.Token : ctx;
		await admission.AdmitAsync(item, ctx).ConfigureAwait(false);
		var written = false;
		try
		{
			written = await base.WaitToWriteAsync(item, ctx).ConfigureAwait(false);
			return written;
		}
		finally
		{
			if (!written)
				admission.Release(item);
		}
	}

	/// <inheritdoc />
	protected override async Task<PipelineResponse> ExportAsync(ArraySegment<TIn> buffer, CancellationToken ctx = default)
	{
		try
		{
			await _core.ProcessAsync(new ReadOnlyMemory<TIn>(buffer.Array, buffer.Offset, buffer.Count), ctx).ConfigureAwait(false);
			return Done;
		}
		finally
		{
			if (_core.Admission is { } admission)
				for (var i = 0; i < buffer.Count; i++)
					admission.Release(buffer.Array![buffer.Offset + i]);
		}
	}
}
