// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using Elastic.Transport;
using Performance.Common;

namespace Elastic.Ingest.Elasticsearch.HttpBenchmarks;

/// <summary>
/// The two ways to hand Elastic.Transport a bulk body, on the same documents and the same server: the batch serialized into a pooled
/// buffer first and sent as <c>PostData.ReadOnlyMemory</c> (what the channel does), against <c>PostData.PipeWriter</c> (transport 2.0, net10+),
/// where the documents are serialized straight into the request, which goes out chunked and is serialized again when the request is retried.
/// </summary>
internal static class BodyBenchmark
{
	private static readonly byte[] Action = "{\"index\":{}}\n"u8.ToArray();

	public static async Task RunAsync(StockData[] data, int serverPort, HttpClient http, int[] batches, int[] concurrencies, bool[] compressions, string arm)
	{
		Console.WriteLine("| body | concurrency | batch | gzip | events/s | MB/s | cpu ms/1k | B/event | gen0 | heap over baseline MB | working set over baseline MB | server ops | lost |");
		Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
		await OneAsync("warm-up", Memory, data.AsSpan(0, Math.Min(data.Length, 50_000)).ToArray(), 4, 1000, false, serverPort, http, report: false);
		foreach (var concurrency in concurrencies)
			foreach (var batch in batches)
				foreach (var gzip in compressions)
				{
				{
					if (arm is "both" or "memory") await OneAsync("memory", Memory, data, concurrency, batch, gzip, serverPort, http, true);
					if (arm is "both" or "pipe") await OneAsync("pipe", Pipe, data, concurrency, batch, gzip, serverPort, http, true);
				}
				}
	}

	private static PostData Memory(StockData[] data, int start, int count, JsonSerializerOptions options, out IDisposable? lease)
	{
		var writer = new PooledWriter(count * 160);
		using (var json = new Utf8JsonWriter(writer))
			for (var i = start; i < start + count; i++)
			{
				writer.Write(Action);
				json.Reset(writer);
				JsonSerializer.Serialize(json, data[i], options);
				json.Flush();
				writer.Write("\n"u8);
			}
		lease = writer;
		return PostData.ReadOnlyMemory(writer.WrittenMemory);
	}

	private static PostData Pipe(StockData[] data, int start, int count, JsonSerializerOptions options, out IDisposable? lease)
	{
		lease = null;
		return PostData.PipeWriter((data, start, count, options), static async (s, pipe, ct) =>
		{
			using var json = new Utf8JsonWriter(pipe);
			for (var i = s.start; i < s.start + s.count; i++)
			{
				pipe.Write(Action);
				json.Reset(pipe);
				JsonSerializer.Serialize(json, s.data[i], s.options);
				json.Flush();
				pipe.Write("\n"u8);
				if (pipe.UnflushedBytes > 32 * 1024)
					_ = await pipe.FlushAsync(ct).ConfigureAwait(false);
			}
			_ = await pipe.FlushAsync(ct).ConfigureAwait(false);
		});
	}

	private delegate PostData BodyFactory(StockData[] data, int start, int count, JsonSerializerOptions options, out IDisposable? lease);

	private static async Task OneAsync(string name, BodyFactory body, StockData[] data, int concurrency, int batch, bool gzip, int port, HttpClient http, bool report)
	{
		var before = await StatsAsync(http, port);
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri($"http://127.0.0.1:{port}")))
		{
			EnableHttpCompression = gzip
		});
		var options = new JsonSerializerOptions();
		var batchCount = (data.Length + batch - 1) / batch;
		var next = -1;
		long failed = 0;

		GC.Collect();
		GC.WaitForPendingFinalizers();
		var self = Process.GetCurrentProcess();
		var cpuBefore = self.TotalProcessorTime;
		var allocatedBefore = GC.GetTotalAllocatedBytes(true);
		var gen0 = GC.CollectionCount(0);
		var clock = Stopwatch.StartNew();

		// the most memory the process held while the run lasted, sampled: the managed heap (which includes the array pool) and the working set
		// minus what it held before the run: the documents being sent are part of the process and the same for both bodies
		var baseHeap = GC.GetTotalMemory(true);
		self.Refresh();
		var baseWorkingSet = self.WorkingSet64;
		long peakHeap = 0, peakWorkingSet = 0;
		using var stop = new CancellationTokenSource();
		var sampler = Task.Run(async () =>
		{
			using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
			try
			{
				while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
				{
					peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
					self.Refresh();
					peakWorkingSet = Math.Max(peakWorkingSet, self.WorkingSet64);
				}
			}
			catch (OperationCanceledException) { }
		});

		await Task.WhenAll(Enumerable.Range(0, concurrency).Select(worker => Task.Run(async () =>
		{
			int b;
			while ((b = Interlocked.Increment(ref next)) < batchCount)
			{
				var start = b * batch;
				var count = Math.Min(batch, data.Length - start);
				var post = body(data, start, count, options, out var lease);
				try
				{
					var response = await transport.RequestAsync<StringResponse>(Elastic.Transport.HttpMethod.POST, "/_bulk", post).ConfigureAwait(false);
					if (!response.ApiCallDetails.HasSuccessfulStatusCode) _ = Interlocked.Increment(ref failed);
				}
				finally { lease?.Dispose(); }
			}
		}))).ConfigureAwait(false);
		clock.Stop();
		await stop.CancelAsync();
		await sampler;

		var cpu = self.TotalProcessorTime - cpuBefore;
		var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
		var after = await StatsAsync(http, port);
		if (!report) return;
		var seconds = clock.Elapsed.TotalSeconds;
		var ops = after.Operations - before.Operations;
		Console.WriteLine("| " + string.Join(" | ", new[]
		{
			name, concurrency.ToString(), batch.ToString(), gzip ? "on" : "off",
			(data.Length / seconds).ToString("N0"),
			((after.Bytes - before.Bytes) / seconds / 1_000_000).ToString("N1"),
			(cpu.TotalMilliseconds / data.Length * 1000).ToString("N1"),
			(allocated / (double)data.Length).ToString("N0"),
			(GC.CollectionCount(0) - gen0).ToString(),
			((peakHeap - baseHeap) / 1_048_576.0).ToString("N0"),
			((peakWorkingSet - baseWorkingSet) / 1_048_576.0).ToString("N0"),
			ops.ToString("N0"),
			(data.Length - ops + Interlocked.Read(ref failed)).ToString("N0")
		}) + " |");
	}

	private static async Task<(long Bytes, long Operations)> StatsAsync(HttpClient http, int port)
	{
		using var doc = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/_stats"));
		return (doc.RootElement.GetProperty("bytes").GetInt64(), doc.RootElement.GetProperty("operations").GetInt64());
	}

	/// <summary>A growing buffer on the array pool, like the one the channel serializes into.</summary>
	private sealed class PooledWriter(int initial) : IBufferWriter<byte>, IDisposable
	{
		private byte[] _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initial, 4096));
		private int _written;

		public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

		public void Advance(int count) => _written += count;

		public Memory<byte> GetMemory(int sizeHint = 0)
		{
			Grow(sizeHint);
			return _buffer.AsMemory(_written);
		}

		public Span<byte> GetSpan(int sizeHint = 0)
		{
			Grow(sizeHint);
			return _buffer.AsSpan(_written);
		}

		private void Grow(int sizeHint)
		{
			var need = _written + Math.Max(sizeHint, 1);
			if (need <= _buffer.Length) return;
			var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(need, _buffer.Length * 2));
			_buffer.AsSpan(0, _written).CopyTo(bigger);
			ArrayPool<byte>.Shared.Return(_buffer);
			_buffer = bigger;
		}

		public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
	}
}
