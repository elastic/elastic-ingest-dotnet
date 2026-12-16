// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Pipelines;

/// <summary>A pipeline of the host, without its types.</summary>
public interface IPipeline : IDisposable
{
	/// <summary>The name.</summary>
	string Name { get; }

	/// <summary>The priority class.</summary>
	string PriorityClass { get; }

	/// <summary>Starts the outputs. The host does this for every pipeline before it starts any input.</summary>
	void Start();

	/// <summary>Starts the inputs that pull.</summary>
	void StartInputs();

	/// <summary>Stops the inputs that pull and waits for their loops, so nothing new is written while the pipeline is drained.</summary>
	Task StopInputsAsync(CancellationToken ctx);

	/// <summary>Takes no more writes and lets what is held reach its end, as far as it can within <paramref name="ctx"/>.</summary>
	Task DrainAsync(TimeSpan inputWait, CancellationToken ctx);
}

/// <summary>
/// A pipeline: events go in, through the processor, to the outputs. Write them in batches with <see cref="WriteBatchAsync(ReadOnlyMemory{TIn},CancellationToken)"/>,
/// which runs the processor on the caller's thread and has no channel, or one at a time with <see cref="TryWrite"/> and <see cref="WaitToWriteAsync"/>,
/// which a channel batches first.
/// </summary>
/// <typeparam name="TIn">What is written.</typeparam>
/// <typeparam name="TOut">What the outputs take.</typeparam>
public sealed class Pipeline<TIn, TOut> : IPipeline, IPipelineWriter<TIn> where TIn : class where TOut : class
{
	private readonly PipelineCore<TIn, TOut> _core;
	private readonly Lazy<PipelineInputChannel<TIn, TOut>> _input;

	internal Pipeline(
		string name,
		string @class,
		PipelineCore<TIn, TOut> core,
		Func<PipelineInputChannel<TIn, TOut>> createInput,
		IReadOnlyList<(string Name, Func<IPipelineWriter<TIn>, CancellationToken, Task> Run, InputRestartOptions Restart)> inputs,
		TimeProvider time
	)
	{
		Name = name;
		PriorityClass = @class;
		_core = core;
		var list = new List<PipelineInput>();
		foreach (var input in inputs)
		{
			var run = input.Run;
			list.Add(new PipelineInput(input.Name, ctx => run(this, ctx), input.Restart, time));
		}
		Inputs = list;
		_input = new Lazy<PipelineInputChannel<TIn, TOut>>(createInput, LazyThreadSafetyMode.ExecutionAndPublication);
	}

	/// <inheritdoc />
	public string Name { get; }

	/// <inheritdoc />
	public string PriorityClass { get; }

	/// <summary>The outputs.</summary>
	public IReadOnlyList<IPipelineOutput<TOut>> Outputs => _core.Outputs;

	/// <summary>The inputs that pull, with how often each was started and what it failed with.</summary>
	public IReadOnlyList<PipelineInput> Inputs { get; }

	/// <summary>
	/// The channel that batches single events, or <c>null</c> until the first <see cref="TryWrite"/> or <see cref="WaitToWriteAsync"/>. A pipeline that is only
	/// written to in batches never has one.
	/// </summary>
	public PipelineInputChannel<TIn, TOut>? InputChannel => _input.IsValueCreated ? _input.Value : null;

	/// <summary>The batches that went through the processor, however they were written.</summary>
	public long ProcessedBatches => _core.ProcessedBatches;

	/// <summary>The events that went into the processor.</summary>
	public long ProcessedEvents => _core.ProcessedEvents;

	/// <summary>The events that came out of it: fewer when it drops, more when it splits.</summary>
	public long ProducedEvents => _core.ProducedEvents;

	/// <summary>The time spent in the processor, on the clock of the host, for the cost of a pipeline.</summary>
	public TimeSpan ProcessingTime => _core.ProcessingTime;

	/// <summary>The batches that waited because the class was over its <see cref="PriorityClassOptions.MaxCpuCores"/>.</summary>
	public long CpuThrottledBatches => _core.ThrottledBatches;

	/// <summary>The time those batches waited, on the clock of the host.</summary>
	public TimeSpan CpuThrottledTime => _core.ThrottledTime;

	/// <summary>The estimated bytes of the events that were admitted and have not been taken by every output yet. Zero without a memory budget.</summary>
	public long MemoryHeldBytes => _core.Admission?.HeldBytes ?? 0;

	/// <summary>The single events <see cref="TryWrite"/> refused because the memory budget of the class had no room.</summary>
	public long MemoryRefusals => _core.Admission?.Refused ?? 0;

	/// <summary>
	/// Writes one event to the input channel, which batches it. Returns false when the channel is full, or when the memory budget of the class has no room,
	/// and does not wait.
	/// </summary>
	public bool TryWrite(TIn item) => _input.Value.TryWrite(item);

	/// <summary>Writes one event to the input channel, waiting for room in it and in the memory budget of the class.</summary>
	public Task<bool> WaitToWriteAsync(TIn item, CancellationToken ctx = default) => _input.Value.WaitToWriteAsync(item, ctx);

	/// <summary>
	/// Processes a batch where it is written: no channel, no copy and no wait when there is room. The task completes when every output took the result, so the
	/// caller is held back by a slow output, by the pipeline's concurrency, by the processing slots of its class, and by its memory budget.
	/// </summary>
	public async ValueTask WriteBatchAsync(ReadOnlyMemory<TIn> batch, CancellationToken ctx = default)
	{
		if (batch.IsEmpty)
			return;
		using var memory = _core.Admission is { } admission ? await admission.AdmitBatchAsync(batch, ctx).ConfigureAwait(false) : null;
		await _core.ProcessAsync(batch, ctx).ConfigureAwait(false);
	}

	/// <inheritdoc cref="WriteBatchAsync(ReadOnlyMemory{TIn},CancellationToken)"/>
	public ValueTask WriteBatchAsync(TIn[] batch, CancellationToken ctx = default) => WriteBatchAsync((ReadOnlyMemory<TIn>)batch, ctx);

	/// <inheritdoc cref="WriteBatchAsync(ReadOnlyMemory{TIn},CancellationToken)"/>
	/// <remarks>A list that is not an array is copied once, because the processor reads a span.</remarks>
	public ValueTask WriteBatchAsync(IReadOnlyList<TIn> batch, CancellationToken ctx = default)
	{
		if (batch is TIn[] array)
			return WriteBatchAsync((ReadOnlyMemory<TIn>)array, ctx);
		var copy = new TIn[batch.Count];
		for (var i = 0; i < copy.Length; i++)
			copy[i] = batch[i];
		return WriteBatchAsync((ReadOnlyMemory<TIn>)copy, ctx);
	}

	/// <inheritdoc />
	public void Start()
	{
		foreach (var output in Outputs)
			output.Start();
	}

	/// <inheritdoc />
	public void StartInputs()
	{
		foreach (var input in Inputs)
			input.Start();
	}

	/// <inheritdoc />
	public async Task StopInputsAsync(CancellationToken ctx)
	{
		foreach (var input in Inputs)
			await input.StopAsync(ctx).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task DrainAsync(TimeSpan inputWait, CancellationToken ctx)
	{
		// the input first, so what it holds is processed into the outputs; then the outputs, which finish what they have in memory
		if (InputChannel is { } input)
			_ = await input.WaitForDrainAsync(inputWait, ctx).ConfigureAwait(false);
		foreach (var output in Outputs)
			await output.DrainAsync(ctx).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public void Dispose()
	{
		foreach (var input in Inputs)
			input.Dispose();
		InputChannel?.Dispose();
		foreach (var output in Outputs)
			output.Dispose();
		_core.Dispose();
	}
}

/// <summary>
/// A pipeline that is only outputs: no input channel and no processor. Write a batch to it and every output takes it. A pipeline whose outputs have a spool
/// is also the way to send what an earlier run left on disk, whether or not anything is ever written to it.
/// </summary>
/// <typeparam name="T">What the outputs take.</typeparam>
public sealed class OutputPipeline<T> : IPipeline where T : class
{
	internal OutputPipeline(string name, string @class, IReadOnlyList<IPipelineOutput<T>> outputs)
	{
		Name = name;
		PriorityClass = @class;
		Outputs = outputs;
	}

	/// <inheritdoc />
	public string Name { get; }

	/// <inheritdoc />
	public string PriorityClass { get; }

	/// <summary>The outputs.</summary>
	public IReadOnlyList<IPipelineOutput<T>> Outputs { get; }

	/// <summary>Hands a batch to every output, in turn. Completes when each took it.</summary>
	public async ValueTask WriteAsync(IReadOnlyList<T> batch, CancellationToken ctx = default)
	{
		foreach (var output in Outputs)
		{
			var write = output.WriteBatchAsync(batch, ctx);
			if (!write.IsCompletedSuccessfully)
				await write.ConfigureAwait(false);
		}
	}

	/// <inheritdoc />
	public void Start()
	{
		foreach (var output in Outputs)
			output.Start();
	}

	/// <inheritdoc />
	public void StartInputs()
	{ }

	/// <inheritdoc />
	public Task StopInputsAsync(CancellationToken ctx) => Task.CompletedTask;

	/// <inheritdoc />
	public async Task DrainAsync(TimeSpan inputWait, CancellationToken ctx)
	{
		foreach (var output in Outputs)
			await output.DrainAsync(ctx).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public void Dispose()
	{
		foreach (var output in Outputs)
			output.Dispose();
	}
}
