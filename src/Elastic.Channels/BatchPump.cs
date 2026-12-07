// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Channels;

/// <summary>
/// A batch the pump read from a source. Its array is the pump's until <see cref="Release"/> or <see cref="Detach"/>, whichever comes first;
/// the pump releases it itself when the export of the batch ends, so an array never leaks, however the export ends.
/// </summary>
internal sealed class PumpBatch<T>
{
	private readonly ArrayPool<T>? _pool;
	private int _gone;

	internal PumpBatch(T[] items, int offset, int count, long position, TimeSpan age, ArrayPool<T>? pool)
	{
		Items = items;
		Offset = offset;
		Count = count;
		Position = position;
		Age = age;
		_pool = pool;
	}

	public T[] Items { get; }
	public int Offset { get; }
	public int Count { get; }

	/// <summary>The zero based position of the first item in the source.</summary>
	public long Position { get; }

	/// <summary>How long the first item waited for the batch to fill.</summary>
	public TimeSpan Age { get; }

	public ArraySegment<T> Segment => new(Items, Offset, Count);

	/// <summary>Gives a rented array back (cleared); does nothing for a slice of the caller's array, or when it was given back already.</summary>
	public void Release()
	{
		if (_pool is null || Interlocked.Exchange(ref _gone, 1) != 0)
			return;
		Array.Clear(Items, Offset, Count);
		_pool.Return(Items);
	}

	/// <summary>The caller takes over returning the array (an outbound buffer that returns it when disposed). The pump will not.</summary>
	public void Detach() => Interlocked.Exchange(ref _gone, 1);
}

/// <summary>
/// Reads a finite source into batches and exports them with a bounded number in flight: the loop that serves
/// <c>IngestAllAsync</c> of a channel and of a bulk sender. It owns what a pull run is (batching, partial-batch age flush,
/// reaping, first fault, cancellation, pooled arrays); how a batch is exported is the caller's.
/// </summary>
/// <typeparam name="T">The item.</typeparam>
/// <typeparam name="TResult">What the export of one batch returns, handed to <c>settled</c>.</typeparam>
internal sealed class BatchPump<T, TResult>(
	ArrayPool<T> pool,
	int batchSize,
	Func<int> limit,
	TimeProvider time,
	TimeSpan? maxBatchAge,
	Func<PumpBatch<T>, Task<TResult>> export,
	Action<PumpBatch<T>, TResult> settled,
	bool sliceArrays = false,
	Func<ValueTask>? admit = null
)
{
	private readonly int _batchSize = Math.Max(1, batchSize);
	private readonly List<(Task<TResult> Task, PumpBatch<T> Batch)> _inflight = [];
	private T[]? _current;
	private int _count;
	private long _currentStart;
	private long _read;
	private long _batches;

	public long Read => _read;
	public long Batches => _batches;

	/// <summary>The batches whose export ended and were reported to <c>settled</c>.</summary>
	public long BatchesSettled { get; private set; }

	/// <summary>The items of those batches.</summary>
	public long ItemsSettled { get; private set; }

	private TimeSpan CurrentAge => _count == 0 ? TimeSpan.Zero : time.GetElapsedTime(_currentStart);

	/// <summary>Pulls <paramref name="source"/> to exhaustion. Completes when every batch settled; throws the first fault.</summary>
	public async Task RunAsync(IEnumerable<T> source, CancellationToken ct)
	{
		try
		{
			if (sliceArrays && source is T[] array)
			{
				// an array is sliced, not copied; the export reads the slice and the pump gives nothing back
				for (var offset = 0; offset < array.Length; offset += _batchSize)
				{
					ct.ThrowIfCancellationRequested();
					var count = Math.Min(_batchSize, array.Length - offset);
					_read += count;
					await StartAsync(new PumpBatch<T>(array, offset, count, offset, TimeSpan.Zero, pool: null)).ConfigureAwait(false);
				}
			}
			else
			{
				foreach (var item in source)
				{
					ct.ThrowIfCancellationRequested();
					await AddAsync(item).ConfigureAwait(false);
				}
				await FlushAsync().ConfigureAwait(false);
			}
			await CompleteAsync().ConfigureAwait(false);
		}
		catch
		{
			await AbortAsync().ConfigureAwait(false);
			throw;
		}
	}

	/// <inheritdoc cref="RunAsync(IEnumerable{T},CancellationToken)"/>
	/// <remarks>With a <c>maxBatchAge</c>, a partial batch is exported once older than that, also while waiting on a slow source.</remarks>
	public async Task RunAsync(IAsyncEnumerable<T> source, CancellationToken ct)
	{
		var enumerator = source.GetAsyncEnumerator(ct);
		try
		{
			while (true)
			{
				var next = enumerator.MoveNextAsync();
				bool hasNext;
				if (next.IsCompleted || _count == 0 || maxBatchAge is null)
					hasNext = await next.ConfigureAwait(false);
				else
				{
					// a slow source with a partial batch waiting: flush it when it gets too old instead of holding it hostage
					var moveNext = next.AsTask();
					var remaining = maxBatchAge.Value - CurrentAge;
					if (remaining > TimeSpan.Zero)
					{
						using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
						var delay = time.DelayAsync(remaining, cts.Token);
						var winner = await Task.WhenAny(moveNext, delay).ConfigureAwait(false);
						if (winner == moveNext)
						{
#if NET8_0_OR_GREATER
							await cts.CancelAsync().ConfigureAwait(false);
#else
							cts.Cancel();
#endif
						}
						else
							await FlushAsync().ConfigureAwait(false);
					}
					else
						await FlushAsync().ConfigureAwait(false);
					hasNext = await moveNext.ConfigureAwait(false);
				}
				if (!hasNext)
					break;
				await AddAsync(enumerator.Current).ConfigureAwait(false);
			}
			await FlushAsync().ConfigureAwait(false);
			await CompleteAsync().ConfigureAwait(false);
		}
		catch
		{
			await AbortAsync().ConfigureAwait(false);
			throw;
		}
		finally
		{
			await enumerator.DisposeAsync().ConfigureAwait(false);
		}
	}

	private async ValueTask AddAsync(T item)
	{
		if (_current is null)
		{
			_current = pool.Rent(_batchSize);
			_currentStart = time.GetTimestamp();
		}
		_current[_count++] = item;
		_read++;
		if (_count >= _batchSize)
			await FlushAsync().ConfigureAwait(false);
	}

	private async Task FlushAsync()
	{
		if (_count == 0 || _current is null)
			return;
		var batch = new PumpBatch<T>(_current, 0, _count, _read - _count, CurrentAge, pool);
		_current = null;
		_count = 0;
		await StartAsync(batch).ConfigureAwait(false);
	}

	private async Task StartAsync(PumpBatch<T> batch)
	{
		try
		{
			// the cap of this call; the gate of a channel is the caller's (admit), after it
			while (_inflight.Count >= Math.Max(1, limit()))
				await ReapOneAsync().ConfigureAwait(false);
			if (admit is not null)
				await admit().ConfigureAwait(false);
		}
		catch
		{
			// never handed over, so it is ours to return
			batch.Release();
			throw;
		}
		_batches++;
		_inflight.Add((ExportAsync(batch), batch));
	}

	private async Task<TResult> ExportAsync(PumpBatch<T> batch)
	{
		try
		{
			return await export(batch).ConfigureAwait(false);
		}
		finally
		{
			batch.Release();
		}
	}

	private async Task ReapOneAsync()
	{
		var done = await Task.WhenAny(_inflight.ConvertAll(static i => (Task)i.Task)).ConfigureAwait(false);
		var index = _inflight.FindIndex(i => i.Task == done);
		var (task, batch) = _inflight[index];
		_inflight.RemoveAt(index);
#pragma warning disable VSTHRD003 // the task is one of ours, started by ExportAsync
		var result = await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
		BatchesSettled++;
		ItemsSettled += batch.Count;
		settled(batch, result);
	}

	private async Task CompleteAsync()
	{
		while (_inflight.Count > 0)
			await ReapOneAsync().ConfigureAwait(false);
	}

	/// <summary>Returns the unsent batch and waits for exports in flight so nothing outlives the call.</summary>
	private async Task AbortAsync()
	{
		if (_current is not null)
		{
			Array.Clear(_current, 0, _count);
			pool.Return(_current);
			_current = null;
			_count = 0;
		}
		try
		{
			await Task.WhenAll(_inflight.ConvertAll(static i => (Task)i.Task)).ConfigureAwait(false);
		}
		catch
		{
			// the first failure is the one that matters
		}
	}
}
