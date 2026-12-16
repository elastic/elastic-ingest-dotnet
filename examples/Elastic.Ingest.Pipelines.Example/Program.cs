// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// Two pipelines in two priority classes. The logs pipeline has a processor that drops and splits, a console output and an archive that is down for a few
// seconds and keeps its backlog in a spool on disk. The metrics pipeline is a LINQ query, and is written to in batches: no channel at all.
// Limits come from appsettings.json: the totals of the shared budgets and what each class guarantees in them.

using Elastic.Channels;
using Elastic.Ingest.Pipelines;
using Elastic.Ingest.Pipelines.Example;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();
var options = configuration.GetSection("Pipelines").Get<PipelineHostOptions>() ?? new PipelineHostOptions();
options.SpoolDirectory = Path.Combine(Path.GetTempPath(), "pipelines-example-spool");
if (Directory.Exists(options.SpoolDirectory))
	Directory.Delete(options.SpoolDirectory, true);

var outageEnds = DateTime.UtcNow.AddSeconds(3);
var delivered = new int[3];

// the ETL step: drop DEBUG, split a multi-line message into one event per line, tag the rest
static void Process(ReadOnlySpan<LogEvent> input, List<LogEvent> output)
{
	foreach (var e in input)
	{
		if (e.Level == "DEBUG")
			continue;
		foreach (var line in e.Message.Split('\n'))
			output.Add(new LogEvent { Level = e.Level, Message = line, Source = "example" });
	}
}

// an output is a channel: the class gives it its export slots and clock, and a spool, if it asks for one, is given to the channel as an option
Func<OutputContext, IPipelineOutput<LogEvent>> Output(int slot, bool spooled, Func<bool> isDown) => ctx =>
{
	var channelOptions = new SinkOptions();
	ctx.Apply(channelOptions.BufferOptions);
	if (spooled)
		channelOptions.BufferOptions.Spool = ctx.OpenSpool();
	var channel = new SinkChannel(channelOptions, isDown, n => Interlocked.Add(ref delivered[slot], n));
	return new DirectOutput<LogEvent>(channel, c => channel.WaitForDrainAsync(TimeSpan.FromSeconds(10), c), channel);
};

using var host = new PipelineHostBuilder(options)
	.AddPipeline<LogEvent, LogEvent>("logs", "critical", Process, p => p
		.AddOutput("console", Output(0, spooled: false, () => false))
		.AddOutput("archive", Output(2, spooled: true, () => DateTime.UtcNow < outageEnds), spooled: true))
	// the same kind of step as a LINQ query over the batch: it runs inside the write, once per batch
	.AddPipeline<LogEvent, LogEvent>("metrics", "bulk",
		batch => batch.Where(e => e.Level != "DEBUG").Select(e => new LogEvent { Level = e.Level, Message = e.Message, Source = "example" }),
		p => p.AddOutput("console", Output(1, spooled: false, () => false)))
	.Build();

await host.StartAsync(default);
var logs = host.Get<LogEvent, LogEvent>("logs");
var metrics = host.Get<LogEvent, LogEvent>("metrics");

for (var i = 0; i < 2000; i += 100)
{
	// logs arrive one at a time and are batched by a channel; metrics arrive in batches and are processed where they are written
	for (var n = i; n < i + 100; n++)
		_ = logs.TryWrite(new LogEvent { Level = n % 5 == 0 ? "DEBUG" : "INFO", Message = $"line {n}\nsecond line of {n}" });
	await metrics.WriteBatchAsync(Enumerable.Range(i, 100).Select(n => new LogEvent { Level = "INFO", Message = $"metric {n}" }).ToArray());
	if (i % 500 == 0)
		await Task.Delay(1000);
}

await host.StopAsync(default);
Console.WriteLine($"logs: {logs.ProcessedEvents} events in, {logs.ProducedEvents} out of the processor; input channel {(logs.InputChannel is null ? "never created" : "created")}");
Console.WriteLine($"metrics: {metrics.ProcessedEvents} events in {metrics.ProcessedBatches} batches; input channel {(metrics.InputChannel is null ? "never created" : "created")}");
Console.WriteLine($"delivered: console(logs) {delivered[0]}, console(metrics) {delivered[1]}, archive {delivered[2]}");
