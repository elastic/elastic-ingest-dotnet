// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Diagnostics;
using System.Text.Json.Serialization;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Transport;
using Performance.Common;

namespace Elastic.Ingest.Elasticsearch.HttpBenchmarks;

[JsonSerializable(typeof(StockData))]
internal sealed partial class StockDataJson : JsonSerializerContext;

/// <summary>
/// A bounded source (an array of documents) loaded three ways over the same server: pushed through an index channel (write every document,
/// wait for the drain), pulled through the same channel (<c>IngestAllAsync</c>), and pulled through a <c>BulkSender</c>. The point of
/// the pull front is that a bounded source needs no buffers, loops or flush timer, so it should be no slower and hold no threads.
/// </summary>
internal static class PullBenchmark
{
	private enum Arm { Push, ChannelPull, SenderPull }

	public static async Task RunAsync(StockData[] data, int serverPort, HttpClient http, int[] batches, int[] concurrencies, string arm, bool serializerContext = false)
	{
		Console.WriteLine("| arm | concurrency | batch | events/s | cpu ms/1k | B/event | gen0 | threads after | server ops | lost |");
		Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|");
		_ = await OneAsync(Arm.Push, data.AsSpan(0, Math.Min(data.Length, 50_000)).ToArray(), 4, 1000, serverPort, http, serializerContext, report: false);
		foreach (var concurrency in concurrencies)
			foreach (var batch in batches)
				foreach (var a in Enum.GetValues<Arm>())
					if (arm == "all" || string.Equals(arm, a.ToString(), StringComparison.OrdinalIgnoreCase))
						_ = await OneAsync(a, data, concurrency, batch, serverPort, http, serializerContext, report: true);
	}

	private static async Task<bool> OneAsync(Arm arm, StockData[] data, int concurrency, int batch, int port, HttpClient http, bool serializerContext, bool report)
	{
		var before = await StatsAsync(http, port);
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri($"http://127.0.0.1:{port}"))));
		GC.Collect();
		GC.WaitForPendingFinalizers();
		var self = Process.GetCurrentProcess();
		var threadsBefore = self.Threads.Count;
		var cpuBefore = self.TotalProcessorTime;
		var allocatedBefore = GC.GetTotalAllocatedBytes(true);
		var gen0 = GC.CollectionCount(0);
		var clock = Stopwatch.StartNew();
		long reported = 0;
		var threadsAfter = 0;

		switch (arm)
		{
			case Arm.Push or Arm.ChannelPull:
				var channelOptions = new IngestChannelOptions<StockData>(transport, BenchContext.Index<StockData>("stock-data-v8"))
				{
					BootstrapMethod = BootstrapMethod.None,
					ExportMaxRetriesCallback = items => Interlocked.Add(ref reported, items.Count),
					ServerRejectionCallback = items => Interlocked.Add(ref reported, items.Count),
					BufferOptions = new BufferOptions
					{
						OutboundBufferMaxSize = batch,
						ExportMaxConcurrency = concurrency,
						InboundBufferMaxSize = Math.Max(100_000, batch * concurrency * 4)
					},
					DisableDiagnostics = true
				};
				if (serializerContext)
					channelOptions.SerializerContext = StockDataJson.Default;
				using (var channel = new IngestChannel<StockData>(channelOptions))
				{
					if (arm == Arm.Push)
					{
						foreach (var d in data)
							if (!channel.TryWrite(d))
								_ = await channel.WaitToWriteAsync(d).ConfigureAwait(false);
						_ = await channel.WaitForDrainAsync(TimeSpan.FromMinutes(5));
					}
					else
					{
						var result = await channel.IngestAllAsync(data, concurrency);
						_ = Interlocked.Add(ref reported, result.RetriesExhausted);
					}
					self.Refresh();
					threadsAfter = self.Threads.Count;
				}
				break;
			default:
				var sent = await BulkSender.IngestAllAsync(transport, StockDataJson.Default.StockData, data, "stock-data-v8",
					options: new IngestAllOptions { BatchSize = batch, MaxConcurrency = concurrency });
				_ = Interlocked.Add(ref reported, sent.Failed);
				self.Refresh();
				threadsAfter = self.Threads.Count;
				break;
		}
		clock.Stop();

		var cpu = self.TotalProcessorTime - cpuBefore;
		var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
		var after = await StatsAsync(http, port);
		if (!report)
			return true;
		var seconds = clock.Elapsed.TotalSeconds;
		var accepted = (after.Operations - before.Operations) - (after.FailedItems - before.FailedItems) - data.Length;
		Console.WriteLine($"| {arm} | {concurrency} | {batch} | {data.Length / seconds:N0} | {cpu.TotalMilliseconds / data.Length * 1000:N1} | {allocated / (double)data.Length:N0} | {GC.CollectionCount(0) - gen0} | {threadsAfter - threadsBefore} | {after.Operations - before.Operations:N0} | {accepted + Interlocked.Read(ref reported):N0} |");
		return true;
	}

	private static async Task<(long Operations, long FailedItems)> StatsAsync(HttpClient http, int port)
	{
		var json = await http.GetStringAsync($"http://127.0.0.1:{port}/_stats");
		using var doc = System.Text.Json.JsonDocument.Parse(json);
		return (doc.RootElement.GetProperty("operations").GetInt64(), doc.RootElement.GetProperty("failed_items").GetInt64());
	}
}
