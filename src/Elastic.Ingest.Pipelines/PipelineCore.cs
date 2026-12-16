// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// The ETL step of a pipeline: a batch in, a batch out, synchronously. Dropping an event is not adding it to <paramref name="output"/>; splitting one is adding
/// several. It runs on whatever thread hands the batch over, so it has no loop, no channel and no wait of its own.
/// </summary>
/// <typeparam name="TIn">What the pipeline is given.</typeparam>
/// <typeparam name="TOut">What the outputs take.</typeparam>
/// <param name="input">The batch: what the caller wrote in one go, or what the input channel flushed by count, size or age.</param>
/// <param name="output">Where the processed events go.</param>
public delegate void BatchProcessor<TIn, TOut>(ReadOnlySpan<TIn> input, List<TOut> output);

/// <summary>
/// What a pipeline does with a batch, however it arrived: take a place in the pipeline's concurrency and its class's processing slots, run the
/// processor, and hand the result to every output in turn. A batch written in one go runs this on the caller's thread; single events are batched by
/// the input channel, whose export runs this. The same counters and limits apply to both.
/// </summary>
internal sealed class PipelineCore<TIn, TOut> : IDisposable where TIn : class where TOut : class
{
	private readonly BatchProcessor<TIn, TOut> _processor;
	private readonly IReadOnlyList<IPipelineOutput<TOut>> _outputs;
	private readonly TimeProvider _time;
	private readonly ExportConcurrencyLimiter.Registration _slots;
	private readonly SemaphoreSlim _concurrency;
	private long _processedBatches;
	private long _processedEvents;
	private long _producedEvents;
	private readonly CpuBudget? _cpu;
	private long _processingTicks;
	private long _throttledBatches;
	private long _throttledTicks;

	public PipelineCore(
		BatchProcessor<TIn, TOut> processor,
		IReadOnlyList<IPipelineOutput<TOut>> outputs,
		TimeProvider time,
		ExportConcurrencyLimiter.Registration slots,
		int concurrency,
		MemoryAdmission<TIn>? admission,
		CpuBudget? cpu = null
	)
	{
		_cpu = cpu;
		_processor = processor;
		_outputs = outputs;
		_time = time;
		_slots = slots;
		_concurrency = new SemaphoreSlim(concurrency, concurrency);
		Admission = admission;
	}

	public MemoryAdmission<TIn>? Admission { get; }

	public IReadOnlyList<IPipelineOutput<TOut>> Outputs => _outputs;

	public long ProcessedBatches => Interlocked.Read(ref _processedBatches);

	public long ProcessedEvents => Interlocked.Read(ref _processedEvents);

	public long ProducedEvents => Interlocked.Read(ref _producedEvents);

	public TimeSpan ProcessingTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref _processingTicks) / _time.TimestampFrequency);

	public long ThrottledBatches => Interlocked.Read(ref _throttledBatches);

	public TimeSpan ThrottledTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref _throttledTicks) / _time.TimestampFrequency);

	public async Task ProcessAsync(ReadOnlyMemory<TIn> batch, CancellationToken ctx)
	{
		if (batch.IsEmpty)
			return;
		// a class that used more than its share waits for it before it takes a place or a slot, so a wait holds nothing that others need
		if (_cpu is not null)
			await WaitForCpuAsync(_cpu, ctx).ConfigureAwait(false);
		// the pipeline's own concurrency first, then a slot of its class: each is taken without a wait when there is room
		await _concurrency.WaitAsync(ctx).ConfigureAwait(false);
		try
		{
			using var slot = _slots.TryAcquire() ?? await _slots.AcquireAsync(ctx).ConfigureAwait(false);
			var produced = new List<TOut>(batch.Length);
			var started = _time.GetTimestamp();
			_processor(batch.Span, produced);
			var used = _time.GetTimestamp() - started;
			_ = Interlocked.Add(ref _processingTicks, used);
			_cpu?.Debit(TimeSpan.FromSeconds((double)used / _time.TimestampFrequency));
			_ = Interlocked.Increment(ref _processedBatches);
			_ = Interlocked.Add(ref _processedEvents, batch.Length);
			_ = Interlocked.Add(ref _producedEvents, produced.Count);
			if (produced.Count == 0)
				return;
			// each output takes the batch in turn; one that has room completes at once and nothing is awaited
			foreach (var output in _outputs)
			{
				var write = output.WriteBatchAsync(produced, ctx);
				if (!write.IsCompletedSuccessfully)
					await write.ConfigureAwait(false);
			}
		}
		finally
		{
			_ = _concurrency.Release();
		}
	}

	private async Task WaitForCpuAsync(CpuBudget cpu, CancellationToken ctx)
	{
		var counted = false;
		for (var delay = cpu.Delay(); delay > TimeSpan.Zero; delay = cpu.Delay())
		{
			if (!counted)
			{
				counted = true;
				_ = Interlocked.Increment(ref _throttledBatches);
			}
			var started = _time.GetTimestamp();
			await CpuBudget.DelayAsync(_time, delay, ctx).ConfigureAwait(false);
			_ = Interlocked.Add(ref _throttledTicks, _time.GetTimestamp() - started);
		}
	}

	public void Dispose()
	{
		_slots.Dispose();
		_concurrency.Dispose();
	}
}
