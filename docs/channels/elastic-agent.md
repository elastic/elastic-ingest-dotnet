---
navigation_title: Elastic Agent HTTP endpoint
---

# Send to the Elastic Agent HTTP endpoint

`ElasticAgentChannel<TEvent>` sends events to the HTTP endpoint input of Elastic Agent, the input of the [Custom HTTP Endpoint Logs integration](https://www.elastic.co/docs/reference/integrations/http_endpoint) (Filebeat's `http_endpoint` input). The agent receives the events and publishes them to its output, so the client needs no Elasticsearch address, no index name and no API key for the cluster. It is in its own package, `Elastic.Ingest.ElasticAgent`, which depends on `Elastic.Channels` and `Elastic.Transport` and not on Elasticsearch. It uses the same buffering, batching and retry machinery as [`IngestChannel<T>`](composable-channel.md).

```shell
dotnet add package Elastic.Ingest.ElasticAgent
```

```csharp
var transport = new DistributedTransport(
    new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://agent:8080"))).DisablePing());

var options = new ElasticAgentChannelOptions<LogLine>(transport, MyJsonContext.Default.LogLine) // <1>
{
    Path = "/ingest", // <2>
    SecretHeader = "X-Secret", // <3>
    SecretValue = secret
};
using var channel = new ElasticAgentChannel<LogLine>(options);

channel.TryWrite(new LogLine("hello"));
await channel.WaitForDrainAsync();
```

1. The metadata of `System.Text.Json` for the event, which needs no reflection. To write the event yourself, pass an `Action<Utf8JsonWriter, TEvent>` that writes one JSON object.
2. The `url` of the integration. `/` by default.
3. The `secret.header` and `secret.value` of the integration.

Which index or data stream the documents go to, and through which ingest pipeline, is the integration's decision (`data_stream.dataset`, `pipeline`): the client does not choose.

## What the channel sends

Each export is one request. Its body is a JSON array with one object for each event of a page of the buffer, which is what the input documents (an object, or an array of objects). The agent makes one document of each object. `BufferOptions` decide how large a page is: `OutboundBufferMaxSize`, and `OutboundBufferMaxBytes` where you need to stay below `max_body_bytes` of the agent or its 25 MiB limit on a signed request.

| Option | Integration setting | |
|---|---|---|
| `Path` | `url` | Defaults to `/`. |
| `Method` | `method` | `POST` by default. `PUT` works too. The transport has no `PATCH`, which the integration also offers. |
| `SecretHeader`, `SecretValue` | `secret.header`, `secret.value` | Set together. |
| `HmacHeader`, `HmacKey`, `HmacAlgorithm`, `HmacPrefix` | `hmac.header`, `hmac.key`, `hmac.type`, `hmac.prefix` | The key and the header are set together. See below. |
| `Compress` | | Gzip. Follows `EnableHttpCompression` of the transport when left alone. |
| `WaitForCompletionTimeout` | | 30 seconds by default, `null` for none. See below. |
| `MaxRetryAfter` | | 30 seconds by default: the longest `Retry-After` of the agent the channel waits for. See below. |

For basic authentication, set it on the transport: `.Authentication(new BasicAuthentication(user, password))`.

### Signed requests

The agent computes the HMAC signature over the bytes of the request as it receives them, so a compressed request is signed compressed. The channel compresses the page itself, signs those bytes, and sends `Content-Encoding: gzip` and the signature, and it switches the transport's own compression off for the request. That needs `Elastic.Transport` 2.1.1 or later, which sends a `Content-Encoding` header of the caller. Signatures are hex, with the `HmacPrefix` in front.

### What a `200` means

With `WaitForCompletionTimeout` the channel asks the agent to answer after it has published the events to its output (`wait_for_completion_timeout`). A `200` then means the events reached the output, and a `504` means they did not in time. The agent publishes when its queue is flushed, which takes about 10 seconds with the default settings of a Beat, so the timeout of the request is the wait plus 15 seconds. Without it, a `200` only says that the agent read the request, and it may lose the events when it stops.

## Failures

| Answer | What the channel does |
|---|---|
| `2xx` | The export is done. |
| No answer (a refused connection, a timeout), `408`, `429`, any `5xx` (`503` when the agent holds too much, `504` when it could not publish in time) | The same page is sent again after the backoff of `BufferOptions.ExportBackoffPeriod`, up to `ExportMaxRetries` times. Then `ExportMaxRetriesCallback` gets the events. |
| Any other answer: `400` (not JSON), `401` (the secret or the signature), `413`, `415`, `405` | The same request would fail again. The events are dropped and `ExportMaxRetriesCallback` gets them at once. |

`ExportResponseCallback` receives every response, with its status and the body the agent sent (`{"message":"incorrect header or header secret"}`), which is how to see why events were dropped.

The agent answers per request, not per event, so a page that is sent again after a lost answer, or after a `504`, may be published twice. Delivery is at least once.

### `Retry-After`

When a retryable answer carries a `Retry-After` header (a number of seconds or an HTTP date), the channel waits that long instead of its own backoff; without one it backs off as above. A `Retry-After` longer than `MaxRetryAfter` (30 seconds by default) is not waited for: the events are dropped at once and `ExportMaxRetriesCallback` gets them, like the answers above that would fail again. `MaxRetryAfter` only matters for an agent that sends the header. A header that is not a number or a date is ignored.

The transport sends to one node, so give it a `SingleNodePool`. The transport itself does not retry a single node, the channel does.

## Tested against a real agent

The integration tests run the channel against Filebeat 9.5.7 in Docker, with the same input and the same checks as the integration (a secret header, an HMAC signature over gzip). They are skipped when Docker is not there. The answers of the agent are also described in [the transport's documentation](https://elastic.github.io/elastic-transport-net/usage/elastic-agent-endpoint/).
