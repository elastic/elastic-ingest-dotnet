// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The pull run of <c>docs/architecture/exporter.md</c>: batching, a bounded number in flight, first fault, cancellation, pooled arrays.</summary>
public class BatchPumpProperties
{
	private sealed class Run
	{
		public readonly List<int> Exported = [];
		public readonly List<long> Positions = [];
		public int Running;
		public int Highest;
		public long Settled;
		public int Calls;
	}

	private static IEnumerable<int> Source(int n, int failAt, int cancelAt, CancellationTokenSource cts)
	{
		for (var i = 0; i < n; i++)
		{
			if (i == cancelAt)
				cts.Cancel();
			if (i == failAt)
				throw new InvalidOperationException("source");
			yield return i;
		}
	}

	private static async IAsyncEnumerable<int> AsyncSource(int n, int failAt, int cancelAt, CancellationTokenSource cts, [EnumeratorCancellation] CancellationToken ct = default)
	{
		foreach (var i in Source(n, failAt, cancelAt, cts))
		{
			await Task.Yield();
			ct.ThrowIfCancellationRequested();
			yield return i;
		}
	}

	private static BatchPump<int, int> Pump(TrackingArrayPool<int> pool, Run run, int batch, int limit, int failBatch, bool slice, TimeProvider? time = null, TimeSpan? age = null) =>
		new(pool, batch, () => limit, time ?? TimeProvider.System, age, async b =>
		{
			var now = Interlocked.Increment(ref run.Running);
			int seen;
			while ((seen = Volatile.Read(ref run.Highest)) < now && Interlocked.CompareExchange(ref run.Highest, now, seen) != seen) { }
			try
			{
				lock (run)
				{
					run.Exported.AddRange(b.Segment);
					run.Positions.Add(b.Position);
					run.Calls++;
				}
				await Task.Yield();
				if (failBatch >= 0 && b.Position / batch == failBatch)
					throw new InvalidOperationException("export");
				return b.Count;
			}
			finally
			{
				Interlocked.Decrement(ref run.Running);
			}
		}, (_, count) => run.Settled += count, sliceArrays: slice);

	/// <summary>Without a fault: every item is exported exactly once, never more batches in flight than the limit, in order at a limit of one.</summary>
	[Test]
	public async Task EveryItemIsExportedOnceWithinTheLimit()
	{
		await Gen.Select(Gen.Int[0, 300], Gen.Int[1, 40], Gen.Int[1, 6], Gen.Bool, Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, limit, useAsync, slice) = x;
			var pool = new TrackingArrayPool<int>();
			var run = new Run();
			var pump = Pump(pool, run, batch, limit, -1, slice);
			var source = Enumerable.Range(0, n).ToArray();
			using var cts = new CancellationTokenSource();
			if (useAsync)
				await pump.RunAsync(AsyncSource(n, -1, -1, cts), CancellationToken.None);
			else
				await pump.RunAsync(slice ? source : source.AsEnumerable(), CancellationToken.None);

			run.Exported.OrderBy(i => i).Should().Equal(source);
			pump.Read.Should().Be(n);
			pump.Batches.Should().Be((n + batch - 1) / batch);
			run.Settled.Should().Be(n);
			run.Highest.Should().BeLessThanOrEqualTo(limit);
			run.Running.Should().Be(0);
			if (limit == 1)
				run.Exported.Should().Equal(source, "one at a time keeps the order");
			pool.AssertBalanced();
			if (slice && !useAsync)
				pool.Rents.Should().Be(0, "an array is sliced, not copied");
		}, iter: 300);
	}

	/// <summary>Whatever goes wrong, nothing outlives the call and every rented array is back; a fault that was planned is thrown.</summary>
	[Test]
	public async Task NothingLeaksWhateverGoesWrong()
	{
		await Gen.Select(Gen.Int[0, 120], Gen.Int[1, 15], Gen.Int[1, 4], Gen.Int[-1, 130], Gen.Int[-1, 130], Gen.Int[-1, 10], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, limit, failAt, cancelAt, failBatch, useAsync) = x;
			var pool = new TrackingArrayPool<int>();
			var run = new Run();
			var pump = Pump(pool, run, batch, limit, failBatch, slice: false);
			using var cts = new CancellationTokenSource();
			Exception? thrown = null;
			try
			{
				if (useAsync)
					await pump.RunAsync(AsyncSource(n, failAt, cancelAt, cts), cts.Token);
				else
					await pump.RunAsync(Source(n, failAt, cancelAt, cts), cts.Token);
			}
			catch (Exception e)
			{
				thrown = e;
			}

			pool.AssertBalanced();
			run.Running.Should().Be(0, "in flight batches are awaited before the call ends");
			var exportFails = failBatch >= 0 && failBatch * batch < n;
			var sourceFails = failAt >= 0 && failAt < n;
			var cancels = cancelAt >= 0 && cancelAt < n;
			if (!exportFails && !sourceFails && !cancels)
				thrown.Should().BeNull();
			else
				thrown.Should().NotBeNull("a fault or a cancellation was planned");
		}, iter: 300);
	}

	/// <summary>A partial batch is handed over once it is older than the age, also while the source waits.</summary>
	[Test]
	public async Task APartialBatchIsNotHeldHostageByASlowSource()
	{
		var time = new FakeTimeProvider();
		var pool = new TrackingArrayPool<int>();
		var run = new Run();
		var pump = Pump(pool, run, batch: 10, limit: 2, failBatch: -1, slice: false, time, TimeSpan.FromSeconds(5));
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		async IAsyncEnumerable<int> Slow()
		{
			yield return 1;
			yield return 2;
			yield return 3;
			await release.Task;
			yield return 4;
		}

		var running = pump.RunAsync(Slow(), CancellationToken.None);
		// the source is waiting on the third batch item: nothing may be exported until the age passed
		await Task.Delay(50);
		lock (run)
			run.Calls.Should().Be(0);
		time.Advance(TimeSpan.FromSeconds(6));
		var deadline = DateTime.UtcNow.AddSeconds(10);
		while (DateTime.UtcNow < deadline)
		{
			lock (run)
				if (run.Calls > 0)
					break;
			await Task.Delay(10);
		}
		lock (run)
			run.Exported.Should().Equal(1, 2, 3);
		release.SetResult(true);
		await running;
		run.Exported.Should().Equal(1, 2, 3, 4);
		pool.AssertBalanced();
	}
}
