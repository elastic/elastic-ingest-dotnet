---
navigation_title: Transport layer
---

# Transport layer

`Elastic.Ingest.Transport` bridges the buffered channel infrastructure with `Elastic.Transport` (`ITransport`). It provides the base class `TransportChannelBase` and the options base `TransportChannelOptionsBase`.

## What it does

`TransportChannelBase` passes the `ITransport` instance from options to the `ExportAsync` method, so subclasses can make HTTP calls without managing transport lifecycle.

```csharp
// Subclass implements:
protected abstract Task<TResponse> ExportAsync(
    ITransport transport,
    ArraySegment<TEvent> items,
    CancellationToken ctx
);
```

In `IngestChannelBase`, this builds a `_bulk` request from the items array and sends it through the transport.

## Transport configuration

The transport is provided through channel options:

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(new Uri("http://localhost:9200"))
);

var options = new IngestChannelOptions<MyDoc>(transport, MyContext.MyDoc.Context);
```

Transport configuration (timeouts, authentication, connection pooling) is handled by `Elastic.Transport` -- the channel inherits whatever is configured on the transport instance.

## Drain timeout

`TransportChannelBase` overrides the drain timeout to use the transport's `RequestTimeout`. This means drain calculations account for how long each bulk request might take, rather than using an arbitrary default.

## What Elastic.Transport 2.0 changes for a channel

The libraries are built and tested against `Elastic.Transport` 2.0. What a channel user sees:

- **A cancelled request is a response, not an exception.** When the `CancellationToken` of the channel options is cancelled while a bulk request is in flight, the transport returns a response with `ApiCallDetails.IsCancelled` set and no node is marked dead. The channel does not retry it and reports it to `ExportExceptionCallback`, like any other bulk request it gives up on.
- **`RequestTimeout` covers reading the body.** A node that answers the headers and then stalls ends the request at the remaining `RequestTimeout`. A connection that breaks while the body is read fails over to the next node, as one that breaks before the headers does.
- **`ConnectionLimit` has no limit by default.** A channel with a high `MaxConcurrency` can open as many connections to a node as it has requests in flight. Set `ConnectionLimit` on the transport to cap it.
- **A node is not taken out of rotation for failures that arrive together.** Concurrent bulk requests that fail on one node count as one failed attempt, so a short outage does not push the node's dead time up for every request in flight.
- **Less work for every request.** Transport 2.0 allocates less per request and reuses the `Uri` of a request that goes to the same node and path as the previous one, which is the case for repeated `_bulk` calls. See the [Elastic.Transport documentation](https://elastic.github.io/elastic-transport-net/) for the measurements; none of them is a measurement of the channel.

### Metrics and traces

`Elastic.Transport` publishes a `Meter` and an `ActivitySource`, both named `Elastic.Transport`, and records nothing until a listener subscribes. Subscribe to them to see the bulk requests of a channel:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter("Elastic.Transport"))
    .WithTracing(t => t.AddSource("Elastic.Transport"));
```

The instruments include `elastic.transport.request.duration`, `elastic.transport.request.attempts`, `elastic.transport.node.dead` and `elastic.transport.nodes`.

## Direct transport calls

Strategies and orchestrators use the transport directly for non-bulk operations (template creation, alias management, rollover). Common patterns:

```csharp
// PUT with body
await transport.PutAsync<StringResponse>(url, PostData.String(body), cancellationToken: ctx);

// HEAD check (exists?)
var head = await transport.HeadAsync(url, ctx);
if (head.ApiCallDetails.HttpStatusCode == 200) { /* exists */ }

// GET with response
var response = await transport.GetAsync<StringResponse>(url, ctx);
```

See [custom strategies](../advanced/custom-strategies.md) for examples of using the transport in your own strategy implementations.
