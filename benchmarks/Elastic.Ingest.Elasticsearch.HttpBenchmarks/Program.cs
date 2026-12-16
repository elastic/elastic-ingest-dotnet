// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Diagnostics;
using Elastic.Channels;
using Elastic.Channels.DiskSpooling;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.HttpBenchmarks;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Transport;
using Performance.Common;

// Throughput and utilization of an index channel over real HTTP.
//
//   dotnet run -c Release --project benchmarks/Elastic.Ingest.Elasticsearch.HttpBenchmarks -- [options]
//
//   --events N          documents per run (default 400000)
//   --producers LIST    tasks that write documents, e.g. 1,4 (default 4)
//   --scenario NAME     healthy | partial (2% of the items answer 429) | flaky (5% of the requests answer 503)
//   --server-delay MS   how long the server takes per request (default 0)
//   --concurrency LIST  ExportMaxConcurrency values, e.g. 1,4,8
//   --batch LIST        OutboundBufferMaxSize values, e.g. 1000,5000
//   --compression LIST  off,on
//   --readonly LIST     false,true (UseReadOnlyMemory)
//   --spool LIST        none | osbuffered | fsyncinterval | fsyncperbatch: the channel without a disk spool, or with one on a directory under the temp path (default none)
//   --body              instead of the channel: the same batches as PostData.ReadOnlyMemory and as PostData.PipeWriter (uses --concurrency, --batch, --compression; --arm memory|pipe runs one, to measure its memory in a process of its own)
//   --pull [ARM]       instead of the channel as above: a bounded array loaded pushed (push), pulled through the channel (channelpull) or a BulkSender (senderpull); all by default (uses --concurrency, --batch, --server-delay)
//   --source-gen       with --pull: give the channel the source generated serializer context the sender always has
//
// The server runs in a child process, so the CPU the client uses is its own.

if (args.Contains("--server"))
{
	var port = int.Parse(Arg("--port", "19200"));
	await BulkServer.RunAsync(port, Arg("--scenario", "healthy"), int.Parse(Arg("--server-delay", "0")), args.Contains("--items"));
	return;
}

string Arg(string name, string fallback)
{
	var i = Array.IndexOf(args, name);
	return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

string[] List(string name, string fallback) => Arg(name, fallback).Split(',', StringSplitOptions.RemoveEmptyEntries);

var events = int.Parse(Arg("--events", "400000"));
var producerCounts = List("--producers", "4").Select(int.Parse).ToArray();
var scenario = Arg("--scenario", "healthy");
var delay = int.Parse(Arg("--server-delay", "0"));
var concurrencies = List("--concurrency", "1,4,8").Select(int.Parse).ToArray();
var batches = List("--batch", "1000,5000").Select(int.Parse).ToArray();
var compressions = List("--compression", "off,on").Select(s => s == "on").ToArray();
var readOnly = List("--readonly", "false,true").Select(bool.Parse).ToArray();
var spools = List("--spool", "none");
var spoolDirectories = new List<string>();

using var http = new HttpClient();
var serverPort = 19200 + Environment.ProcessId % 500;
var dll = typeof(BulkServer).Assembly.Location;
var server = Process.Start(new ProcessStartInfo("dotnet", $"\"{dll}\" --server --port {serverPort} --scenario {scenario} --server-delay {delay}{(args.Contains("--pull") ? " --items" : "")}")
{
	RedirectStandardOutput = true,
	UseShellExecute = false
})!;
try
{
	while (await server.StandardOutput.ReadLineAsync() is { } line && line != "READY") { }

	var data = StockData.CreateSampleData(events);
	Console.WriteLine($"{events:N0} documents, scenario {scenario}, {Environment.ProcessorCount} cores, server on port {serverPort}");
	Console.WriteLine();
	if (args.Contains("--pull"))
	{
		var pi = Array.IndexOf(args, "--pull");
		await PullBenchmark.RunAsync(data, serverPort, http, batches, concurrencies, pi + 1 < args.Length && !args[pi + 1].StartsWith("--", StringComparison.Ordinal) ? args[pi + 1] : "all", args.Contains("--source-gen"));
		return;
	}
	if (args.Contains("--body"))
	{
		await BodyBenchmark.RunAsync(data, serverPort, http, batches, concurrencies, compressions, Arg("--arm", "both"));
		return;
	}

	Console.WriteLine("| producers | concurrency | batch | gzip | readonly | spool | events/s | MB/s | cpu % | cpu ms/1k | B/event | gen0 | gen2 | blocked % | drain ms | slot util % | server cpu ms/1k | server ops | accepted - written | reported | lost |");
	Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

	// one run to warm the JIT and the connections, not reported
	await RunAsync(data.AsSpan(0, Math.Min(data.Length, 50_000)).ToArray(), 4, 4, 1000, false, false, "none", report: false);
	foreach (var producers in producerCounts)
		foreach (var concurrency in concurrencies)
			foreach (var batch in batches)
				foreach (var gzip in compressions)
					foreach (var ro in readOnly)
						foreach (var spool in spools)
							await RunAsync(data, producers, concurrency, batch, gzip, ro, spool, report: true);
}
finally
{
	server.Kill(true);
	foreach (var directory in spoolDirectories)
		if (Directory.Exists(directory))
			Directory.Delete(directory, true);
}

async Task RunAsync(StockData[] data, int producers, int concurrency, int batch, bool gzip, bool useReadOnlyMemory, string spool, bool report)
{
	var spoolDirectory = Path.Combine(Path.GetTempPath(), "spool-http-" + Guid.NewGuid().ToString("N"));
	spoolDirectories.Add(spoolDirectory);
	var baseline = await StatsAsync();
	var settings = new TransportConfiguration(new SingleNodePool(new Uri($"http://127.0.0.1:{serverPort}")))
	{
		EnableHttpCompression = gzip
	};
	var transport = new DistributedTransport(settings);

#pragma warning disable CS0618 // UseReadOnlyMemory is obsolete, the benchmark compares it
	long reported = 0;
	var options = new IngestChannelOptions<StockData>(transport, BenchContext.Index<StockData>("stock-data-v8"))
	{
		BootstrapMethod = BootstrapMethod.None,
		// the documents the channel gave up on and told the caller about: a document is written, or reported, or lost
		ExportMaxRetriesCallback = items => Interlocked.Add(ref reported, items.Count),
		ServerRejectionCallback = items => Interlocked.Add(ref reported, items.Count),
		BufferOptions = new BufferOptions
		{
			OutboundBufferMaxSize = batch,
			ExportMaxConcurrency = concurrency,
			InboundBufferMaxSize = Math.Max(100_000, batch * concurrency * 4)
		},
		UseReadOnlyMemory = useReadOnlyMemory,
		DisableDiagnostics = true
	};
	if (!string.Equals(spool, "none", StringComparison.OrdinalIgnoreCase))
		options.BufferOptions.Spool = new DiskSpool(new DiskSpoolOptions
		{
			Directory = spoolDirectory,
			Durability = spool.ToLowerInvariant() switch
			{
				"osbuffered" => SpoolDurability.OsBuffered,
				"fsyncperbatch" => SpoolDurability.FsyncPerBatch,
				_ => SpoolDurability.FsyncInterval
			},
			// the benchmark measures the cost of the disk, not of waiting for it to have room
			MaxBytes = 8L << 30
		});
#pragma warning restore CS0618
	using var channel = new IngestChannel<StockData>(options);

	GC.Collect();
	GC.WaitForPendingFinalizers();
	var self = Process.GetCurrentProcess();
	var cpuBefore = self.TotalProcessorTime;
	var serverCpuBefore = Process.GetProcessById(server.Id).TotalProcessorTime;
	var allocatedBefore = GC.GetTotalAllocatedBytes(true);
	var gen0 = GC.CollectionCount(0);
	var gen2 = GC.CollectionCount(2);
	var clock = Stopwatch.StartNew();
	long blocked = 0;

	var slice = (data.Length + producers - 1) / producers;
	await Task.WhenAll(Enumerable.Range(0, producers).Select(p => Task.Run(async () =>
	{
		for (var i = p * slice; i < Math.Min(data.Length, (p + 1) * slice); i++)
			if (!channel.TryWrite(data[i]))
			{
				_ = Interlocked.Increment(ref blocked);
				// a write that was refused (the inbound buffer stayed full for the second the channel waits) is told to the caller: it is reported, not lost
				if (!await channel.WaitToWriteAsync(data[i]).ConfigureAwait(false))
					_ = Interlocked.Increment(ref reported);
			}
	})));
	var written = clock.Elapsed;
	var drained = await channel.WaitForDrainAsync(TimeSpan.FromMinutes(5));
	clock.Stop();

	var cpu = self.TotalProcessorTime - cpuBefore;
	self.Refresh();
	var serverCpu = Process.GetProcessById(server.Id).TotalProcessorTime - serverCpuBefore;
	var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
	var stats = await StatsAsync();

	if (!report) return;
	var accepted = (stats.Operations - baseline.Operations) - (stats.FailedItems - baseline.FailedItems) - data.Length;
	var seconds = clock.Elapsed.TotalSeconds;
	var bytes = stats.Bytes - baseline.Bytes;
	Console.WriteLine(string.Join(" | ", new[]
	{
		"", producers.ToString(), concurrency.ToString(), batch.ToString(), gzip ? "on" : "off", useReadOnlyMemory ? "true" : "false", spool,
		(data.Length / seconds).ToString("N0"),
		(bytes / seconds / 1_000_000).ToString("N1"),
		(cpu.TotalSeconds / seconds / Environment.ProcessorCount * 100).ToString("N0"),
		(cpu.TotalMilliseconds / data.Length * 1000).ToString("N1"),
		(allocated / (double)data.Length).ToString("N0"),
		(GC.CollectionCount(0) - gen0).ToString(),
		(GC.CollectionCount(2) - gen2).ToString(),
		(Interlocked.Read(ref blocked) * 100.0 / data.Length).ToString("N1"),
		(clock.Elapsed - written).TotalMilliseconds.ToString("N0"),
		// what the export slots could do if every request took only the time the server needs: concurrency x batch per delay
		delay > 0 ? (data.Length / seconds / (concurrency * (double)batch / (delay / 1000.0)) * 100).ToString("N0") : "-",
		(serverCpu.TotalMilliseconds / data.Length * 1000).ToString("N1"),
		(stats.Operations - baseline.Operations).ToString("N0") + (drained ? "" : " NOT DRAINED"),
		// the operations the server took and did not reject, against the documents written: below zero a document was lost, above it one
		// was delivered twice
		accepted.ToString("N0"),
		Interlocked.Read(ref reported).ToString("N0"),
		// below zero a document vanished without a word, above it one was delivered twice or both written and reported
		(accepted + Interlocked.Read(ref reported)).ToString("N0")
	}).Trim() + " |");
}

async Task<(long Bytes, long Operations, long FailedItems)> StatsAsync()
{
	var json = await http.GetStringAsync($"http://127.0.0.1:{serverPort}/_stats");
	using var doc = System.Text.Json.JsonDocument.Parse(json);
	return (doc.RootElement.GetProperty("bytes").GetInt64(), doc.RootElement.GetProperty("operations").GetInt64(), doc.RootElement.GetProperty("failed_items").GetInt64());
}
