// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Serialization;
using System.Threading.Channels;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch;
using Elastic.Mapping;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;

var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (sender, eventArgs) =>
{
	cancellationTokenSource.Cancel();
	eventArgs.Cancel = true;
};

const int numDocs = 1_000;
var bufferOptions = new BufferOptions
{
	InboundBufferMaxSize = 1_000_000,
	OutboundBufferMaxSize = 10,
	BoundedChannelFullMode = BoundedChannelFullMode.Wait
};

var memoryBefore = GC.GetTotalMemory(false);

await DoWork();

// This is not really indicative because the channel is still draining at this point in time
var memoryAfter = GC.GetTotalMemory(false);
Console.WriteLine($"Memory before: {memoryBefore} bytes");
Console.WriteLine($"Memory after: {memoryAfter} bytes");
var memoryUsed = memoryAfter - memoryBefore;
Console.WriteLine($"Memory used: {memoryUsed} bytes");
GC.Collect();
var memoryAfterCollect = GC.GetTotalMemory(false);
Console.WriteLine($"Memory used after collect: {memoryAfterCollect} bytes");

async Task DoWork()
{
	using var channel = SetupElasticsearchChannel();

	await PushToChannel(channel);
}


async Task PushToChannel(IngestChannel<MyDocument> c)
{
	var random = new Random();
	ArgumentNullException.ThrowIfNull(c);

	Console.WriteLine($"---> Bootstrapping Elasticsearch");
	await c.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

	foreach (var i in Enumerable.Range(0, numDocs))
		await DoChannelWrite(i, cancellationTokenSource.Token);

	Console.WriteLine("---> Wrote all documents");

	var drained = await c.WaitForDrainAsync();
	Console.WriteLine(!drained
		? $"---> Failed to drain channel {c.InflightExportOperations} pending buffers."
		: $"---> Drained channel {c.InflightEvents} pending buffers.");
	await c.RefreshAsync();

	async Task DoChannelWrite(int i, CancellationToken cancellationToken)
	{
		var message = $"Logging information {i} - Random value: {random.NextDouble()}";
		var doc = new MyDocument { Message = message };
		if (await c.WaitToWriteAsync(cancellationToken) && c.TryWrite(doc))
			return;

		Console.WriteLine("Failed To write");
	}
}

IngestChannel<MyDocument> SetupElasticsearchChannel()
{
	var apiKey = Environment.GetEnvironmentVariable("ELASTIC_API_KEY") ?? throw new Exception();
	var url = Environment.GetEnvironmentVariable("ELASTIC_URL") ?? throw new Exception();

	var configuration = new ElasticsearchConfiguration(new Uri(url), new ApiKey(apiKey));
	var transport = new DistributedTransport(configuration);
	// where the documents go and what the index looks like: one type context, no inference endpoint to create
	var typeContext = new ElasticsearchTypeContext(
		() => "{}",
		() => """{ "properties": { "message": { "type": "text" } } }""",
		() => "{}",
		"hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = "playground", DatePattern = "yyyy.MM.dd.HHmmss" },
		new SearchStrategy { ReadAlias = "playground-search" },
		EntityTarget.Index)
	{
		MappedType = typeof(MyDocument),
	};
	var c = new IngestChannel<MyDocument>(
		new IngestChannelOptions<MyDocument>(transport, typeContext)
		{
			BufferOptions = bufferOptions,
			CancellationToken = cancellationTokenSource.Token,
			SerializerContext = ExampleJsonSerializerContext.Default,
			ExportResponseCallback = (c, _) =>
			{
				Console.WriteLine($"{c.ApiCallDetails.HttpMethod} Response: {c.ApiCallDetails.HttpStatusCode}");
			}
		});

	return c;
}

#pragma warning disable CA1050
public class MyDocument
#pragma warning restore CA1050
{
	[JsonPropertyName("message")]
	public string Message { init; get; } = null!;
}

[JsonSerializable(typeof(MyDocument))]
internal sealed partial class ExampleJsonSerializerContext : JsonSerializerContext;

