// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Serialization;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Mapping;
using Elastic.Transport;

var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (sender, eventArgs) =>
{
	cancellationTokenSource.Cancel();
	eventArgs.Cancel = true;
};

const int numDocs = 1_000;

var invoker = new InMemoryRequestInvoker();
var pool = new StaticNodePool([new Node(new Uri("http://localhost:9200"))]);
var configuration = new TransportConfiguration(pool, invoker);
var transport = new DistributedTransport(configuration);
// the channel writes where the generated type context says: the data stream logs-smoketest-default
var typeContext = SmokeMappingContext.MyDocument.Context;
if (typeContext.IndexStrategy?.DataStreamName != "logs-smoketest-default")
	throw new InvalidOperationException($"unexpected data stream: {typeContext.IndexStrategy?.DataStreamName}");
// the generated mappings and settings are constants: no reflection, so they must work in the published binary
if (!typeContext.GetMappingsJson().Contains("\"@timestamp\"") || !typeContext.GetMappingsJson().Contains("\"keyword\""))
	throw new InvalidOperationException($"unexpected mappings: {typeContext.GetMappingsJson()}");
if (string.IsNullOrEmpty(typeContext.Hash) || typeContext.Hash != SmokeMappingContext.MyDocument.Context.Hash)
	throw new InvalidOperationException("unstable hash");
Console.WriteLine($"mapping hash {typeContext.Hash}");
var options = new IngestChannelOptions<MyDocument>(transport, typeContext)
{
	SerializerContext = ExampleJsonSerializerContext.Default,
	ExportBufferCallback = () => Console.Write('.'),
	ExportMaxRetriesCallback = _ => Console.Write('!'),
	ExportExceptionCallback = e => Console.WriteLine(e),
	BufferOptions = { ExportMaxConcurrency = 1, OutboundBufferMaxSize = numDocs / 10 }
};

var channel = new IngestChannel<MyDocument>(options);
await PushToChannel(channel);
await channel.WaitForDrainAsync();
Console.WriteLine();
Console.WriteLine(channel);
// the channel bootstrapped itself before its first export, in the published binary too: the step plan, the template bodies and their hash
if (string.IsNullOrEmpty(channel.ChannelHash))
	throw new InvalidOperationException("the channel did not bootstrap before its first export");
Console.WriteLine($"channel hash {channel.ChannelHash}");

// channel-free: one _bulk request per call, then the one-off "store this list" helper
var sender = BulkSender.Create(transport, ExampleJsonSerializerContext.Default.MyDocument,
	static _ => BulkAction.Create(), target: "logs-smoketest-default");
var sent = await sender.SendAsync(new[] { new MyDocument { Message = "sent" }, new MyDocument { Message = "again" } });
Console.WriteLine($"BulkSender status: {sent.ApiCallDetails.HttpStatusCode}");

var all = await BulkSender.IngestAllAsync(transport, ExampleJsonSerializerContext.Default.MyDocument,
	Enumerable.Range(0, 250).Select(i => new MyDocument { Message = $"doc {i}" }), "logs-smoketest-default",
	options: new IngestAllOptions { BatchSize = 100, MaxConcurrency = 1, Retry = BulkRetryPolicy.None });
Console.WriteLine($"IngestAllAsync read {all.Read} in {all.Batches} batches");

// pull a finite sequence through the channel
var pulled = await channel.IngestAllAsync(Enumerable.Range(0, 250).Select(i => new MyDocument { Message = $"pull {i}" }));
Console.WriteLine($"channel.IngestAllAsync read {pulled.Read} in {pulled.Batches} batches");



async Task PushToChannel(IngestChannel<MyDocument> c)
{
	var random = new Random();
	ArgumentNullException.ThrowIfNull(c);

	foreach (var i in Enumerable.Range(0, numDocs))
		await DoChannelWrite(i, cancellationTokenSource.Token);

	async Task DoChannelWrite(int i, CancellationToken cancellationToken)
	{
		var message = $"Logging information {i} - Random value: {random.NextDouble()}";
		var doc = new MyDocument { Message = message };
		if (await c.WaitToWriteAsync(cancellationToken) && c.TryWrite(doc))
			return;

		Console.WriteLine("Failed To write");
	}
}




#pragma warning disable CA1050
[ElasticsearchMappingContext]
[DataStream<MyDocument>(Type = "logs", Dataset = "smoketest", Namespace = "default")]
public static partial class SmokeMappingContext;

public class MyDocument
#pragma warning restore CA1050
{
	[JsonPropertyName("@timestamp")]
	public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

	[JsonPropertyName("message")]
	[Keyword]
	public string Message { get; init; } = null!;
}

[JsonSerializable(typeof(MyDocument))]
internal sealed partial class ExampleJsonSerializerContext : JsonSerializerContext;
