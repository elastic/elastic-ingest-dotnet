// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

global using Elastic.Transport;
global using Elastic.Ingest.Elasticsearch.Benchmarks;
global using Elastic.Ingest.Elasticsearch.Indices;
global using BenchmarkDotNet.Attributes;

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using System.Globalization;
using Elastic.Ingest.Elasticsearch.Benchmarks.Benchmarks;
using Perfolizer.Metrology;

#if DEBUG
// MANUALLY RUN A BENCHMARKED METHOD DURING DEBUGGING

//var bm = new BulkIngestion();
//bm.Setup();
//await bm.BulkAllAsync()
//Console.WriteLine("DONE");

var bm = new BulkRequestCreationWithFixedIndexNameBenchmarks();
bm.Setup();
await bm.WriteToStreamAsync();

var length = bm.MemoryStream.Length;

bm.MemoryStream.Position = 0;
var sr = new StreamReader(bm.MemoryStream);
var json = sr.ReadToEnd();

Console.ReadKey();
#else
var config = ManualConfig.Create(DefaultConfig.Instance);
config.SummaryStyle = new SummaryStyle(CultureInfo.CurrentCulture, true, SizeUnit.B, null!, ratioStyle: BenchmarkDotNet.Columns.RatioStyle.Percentage);
config.AddDiagnoser(MemoryDiagnoser.Default);

if (args.Contains("--item-identity"))
{
	if (args.Contains("--short")) config.AddJob(BenchmarkDotNet.Jobs.Job.ShortRun);
	BenchmarkRunner.Run<BulkItemIdentityBenchmarks>(config);
}
else if (args.Contains("--channel"))
{
	// the channel machinery on its own: dotnet run -c Release -- --channel [--short]
	if (args.Contains("--short")) config.AddJob(BenchmarkDotNet.Jobs.Job.ShortRun);
	BenchmarkRunner.Run<ChannelBenchmarks>(config);
}
else if (args.Contains("--bulk-ingestion"))
{
	// 100,000 documents through an index channel: dotnet run -c Release -- --bulk-ingestion
	BenchmarkRunner.Run<BulkIngestionBenchmarks>(config);
}
else if (args.Contains("--retry-buffer"))
{
	// the step that decides which documents of a response are retried: dotnet run -c Release -- --retry-buffer [--short]
	if (args.Contains("--short")) config.AddJob(BenchmarkDotNet.Jobs.Job.ShortRun);
	BenchmarkRunner.Run<RetryBufferBenchmarks>(config);
}
else if (args.Contains("--disk-spool"))
{
	// what a durable batch costs, by durability: dotnet run -c Release -- --disk-spool [--short]
	if (args.Contains("--short")) config.AddJob(BenchmarkDotNet.Jobs.Job.ShortRun);
	BenchmarkRunner.Run<DiskSpoolBenchmarks>(config);
}
else if (args.Contains("--bulk-sender"))
{
	// quick comparison run: dotnet run -c Release -- --bulk-sender [--short]
	if (args.Contains("--short")) config.AddJob(BenchmarkDotNet.Jobs.Job.ShortRun);
	BenchmarkRunner.Run<BulkSenderBenchmarks>(config);
}
else
	BenchmarkRunner.Run<BulkRequestCreationForDataStreamBenchmarks>(config);
#endif
