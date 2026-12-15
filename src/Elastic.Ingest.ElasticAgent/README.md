# Elastic.Ingest.ElasticAgent

A buffered channel that sends events to the HTTP endpoint input of [Elastic Agent](https://www.elastic.co/docs/reference/integrations/http_endpoint) (the Custom HTTP Endpoint Logs integration, the `http_endpoint` input of Filebeat), built on [`Elastic.Channels`](https://www.nuget.org/packages/Elastic.Channels) and [`Elastic.Transport`](https://www.nuget.org/packages/Elastic.Transport).

```csharp
var transport = new DistributedTransport(
    new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://agent:8080"))).DisablePing());

var options = new ElasticAgentChannelOptions<LogLine>(transport, MyJsonContext.Default.LogLine)
{
    Path = "/ingest",
    SecretHeader = "X-Secret",
    SecretValue = secret
};
using var channel = new ElasticAgentChannel<LogLine>(options);

channel.TryWrite(new LogLine("hello"));
await channel.WaitForDrainAsync();
```

- One request per exported page of the buffer, with a JSON array of the events, which is the form the integration documents.
- Authentication with a secret header or an HMAC signature (`sha256` or `sha1`, with a prefix). With gzip the channel signs the compressed bytes, which are the bytes the agent verifies (needs `Elastic.Transport` 2.1.1).
- `wait_for_completion_timeout` (30 seconds by default), so a `200` means the events reached the output of the agent.
- Retries of the answers that can pass (no answer, `408`, `429`, `5xx`); events that would fail again (`400`, `401`, `413`, `415`) are dropped at once and reported to `ExportMaxRetriesCallback`. Delivery is at least once.
- No reflection with a `JsonTypeInfo`, and AOT compatible on `net8.0+`.

It does not depend on Elasticsearch: use `Elastic.Ingest.Elasticsearch` to write to a cluster. To register the channel with `Microsoft.Extensions.DependencyInjection` and read its options from configuration, use `AddElasticAgentChannel` of `Elastic.Ingest.Extensions.DependencyInjection`.

## Documentation

Full documentation: **<https://elastic.github.io/elastic-ingest-dotnet/channels/elastic-agent/>**
