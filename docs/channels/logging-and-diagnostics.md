---
navigation_title: Logging and diagnostics
---

# Logging and diagnostics

A channel works on its own threads, so you learn what it does from three places: callbacks you wire to your logger, the state of the channel itself, and OpenTelemetry compatible metrics.

## Logging with `ILogger`

`Elastic.Channels` does not depend on `Microsoft.Extensions.Logging`. A channel reports what happens to your documents through callbacks on its options. Two ways to connect them to a logger:

::::{tab-set}
:group: logging

:::{tab-item} With the package
:sync: package

```shell
dotnet add package Elastic.Ingest.Extensions.DependencyInjection
```

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
options.LogWith(loggerFactory);

using var channel = new IngestChannel<Product>(options);
```

`LogWith` sets every callback in one call, with fixed event ids and structured fields (see the [events](#log-events)). It is named like the `LogWith` of `Elastic.Transport` on purpose, and the two work together: see [with the transport's logging](#with-the-transports-logging).

- It takes an `ILogger`, or an `ILoggerFactory`. A factory makes a logger with the category `Elastic.Ingest`, a dot and the name of the document type, so channels for different documents log apart and one filter on `Elastic.Ingest` covers all of them. Pass `categoryName` to choose your own.
- On the options of an Elasticsearch channel it also logs the documents Elasticsearch rejected, with the status and the reason of the first one as `FirstRejection`. For other channels pass `describeRejection` to say why a rejected document was rejected, or leave it out and the field is empty.
- Callbacks you set **before** the call still run, after the log line is written. A callback you set **after** the call replaces the one of the logger, so call `LogWith` last.
- Nothing the logger throws reaches the threads of the channel.
- The events that fire for every document (`PublishToInbound` and `PublishToInboundFailed`, at `Trace`) are only connected when `Trace` is enabled for the logger at the time of the call. Everything else costs a level check per event.

With the container, `AddIngestChannel` does this for you: see [dependency injection](dependency-injection.md).
:::

:::{tab-item} By hand
:sync: manual

Set the callbacks you care about. You decide what is logged, at which level and with which fields:

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    ExportExceptionCallback = e =>
        logger.LogError(e, "Export to Elasticsearch failed"),
    ExportMaxRetriesCallback = docs =>
        logger.LogError("Gave up on {Count} documents after retries", docs.Count),
    ExportRetryCallback = docs =>
        logger.LogWarning("Retrying {Count} documents", docs.Count),
    ServerRejectionCallback = rejected =>
        logger.LogError("Elasticsearch rejected {Count} documents, first status {Status}", rejected.Count, rejected[0].Item2.Status),
    ItemsAbandonedCallback = count =>
        logger.LogError("{Count} documents were lost when the channel was disposed", count)
};
```

For tracing the machinery itself, `IChannelCallbacks` has hooks for the moments of a document's journey: `PublishToInboundChannelCallback` and its failure twin, `PublishToOutboundChannelCallback`, `ExportItemsAttemptCallback` (attempt number and item count), `ExportResponseCallback` (the response and the size of the buffer) and `ExportBufferCallback` (a buffer was flushed and is done). They are cheap to leave unset.
:::
::::

What each callback tells you, and when an outcome ends in one, is in [failure handling](failure-handling.md). Callbacks run on the channel's threads: keep them short and never throw from one.

### Log events

The ids and names are fixed, and public as `ChannelLoggingExtensions.<Name>EventId`, so an alert or a filter can match on them. Ids below 1010 are the ones that say a document was lost or an export failed.

| Id | Name | Level | Fields | Written when |
|----|------|-------|--------|--------------|
| 1001 | `ExportFailed` | Error | exception | An export threw, or the server answered a bulk request with an error status |
| 1002 | `ExportRetrying` | Warning | `Count` | Documents are going to be sent again after a backoff |
| 1003 | `ExportGaveUp` | Error | `Count` | Documents were retried as often as allowed, or the export threw and was not retried |
| 1004 | `ItemsRejected` | Error | `Count`, `FirstRejection` | The server rejected documents and they are not retried |
| 1005 | `ItemsAbandoned` | Error | `Count` | The channel was disposed while accepted documents had not reached an end |
| 1006 | `ItemDropped` | Warning | none | A document was dropped because the buffer is full. One event per document |
| 1007 | `ItemTooLarge` | Warning | `Bytes` | A document is larger than the outbound buffer allows. Not on `netstandard2.0` |
| 1010 | `ExportAttempt` | Debug | `Attempt`, `Count` | An attempt to export a batch starts |
| 1011 | `ExportResponse` | Debug | `Count`, `ElapsedMilliseconds`, `Bytes` | An export returned a response |
| 1012 | `ExportDone` | Debug | none | A batch is done, whatever the outcome |
| 1013 | `ExportRetryable` | Debug | `Count` | A response asked for documents to be sent again |
| 1020 | `InboundStarted` | Debug | none | The thread that reads the inbound buffer started |
| 1021 | `OutboundStarted` | Debug | none | The thread that reads the outbound buffer started |
| 1022 | `OutboundExited` | Debug | none | The thread that reads the outbound buffer ended |
| 1023 | `PublishToOutboundFailed` | Warning | none | The inbound buffer could not hand a batch to the outbound buffer |
| 1024 | `PublishToOutbound` | Trace | none | The inbound buffer handed a batch to the outbound buffer |
| 1025 | `PublishToInbound` | Trace | none | A document was written to the inbound buffer. One event per document |
| 1026 | `PublishToInboundFailed` | Trace | none | A document was refused by the inbound buffer. One event per document |

A document the channel accepted and then lost ends in exactly one of events 1003, 1004 and 1005. A document the buffer refused or dropped is event 1006 (or 1026 at `Trace`). Only these and event 1001 are logged at `Error`. Alert on the errors and read the rest when you investigate.

### With the transport's logging

`Elastic.Transport.Extensions.DependencyInjection` has a `LogWith` for the transport: it logs each request, and each node that leaves or returns to the rotation. The two do not clash, so use both and read the same log from the request up to the channel.

| | Transport | Channel |
|---|---|---|
| Category | `Elastic.Transport` | `Elastic.Ingest`, a dot and the document type |
| Event ids | 1 to 3 (`RequestCompleted`, `NodeMarkedDead`, `NodeRecovered`) | 1001 and up |
| Says | a request completed, a node changed state | a batch was retried, given up on, rejected or lost |

A bulk request that fails shows up twice, on purpose: as a `RequestCompleted` warning from the transport with the status of the request, and as an `ExportFailed` or `ExportRetrying` entry from the channel with what happened to your documents. With the container, `AddElasticTransport` and `AddIngestChannel` each add their own, and either can be turned off (`disableLogging`).

## The state of a channel

Every channel keeps a small diagnostics listener unless you set `DisableDiagnostics = true` on the options. It is what `ToString()` reads:

```csharp
Console.WriteLine(channel);
```

The output holds what the listener saw (buffers exported, retries, the first exception) and the live numbers: documents in flight, the batch size, the concurrency and the number of export tasks. `channel.DiagnosticsListener?.ObservedException` is the first exception an export threw. A channel that is not set up for diagnostics falls back to the plain type name.

`channel.ExportConcurrencyTarget` is the number of exports allowed to run at once right now. It sits below `ExportMaxConcurrency` while [adaptive concurrency](../architecture/adaptive-concurrency.md) holds the channel back.

## Metrics

Metrics are off by default and cost nothing until you ask for them:

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    EnableMetrics = true,
    MetricsName = "products"
};
```

They are published through a `System.Diagnostics.Metrics` meter named `Elastic.Channels`, so the OpenTelemetry SDK, `dotnet-counters` and a `MeterListener` all read them:

```csharp
services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Elastic.Channels"));
```

[Metrics](metrics.md) lists every instrument and says how to read them: the backlog, blocked writes, retries, how items end, and the concurrency the channel runs.

## Which one when

| You want to | Use |
|-------------|-----|
| Know that a document was lost, and how many | events 1003, 1004 and 1005 (`ExportMaxRetriesCallback`, `ServerRejectionCallback`, `ItemsAbandonedCallback`) |
| Alert on a growing backlog or on pushback | [metrics](metrics.md) |
| Look at a channel in a debugger or a log line | `channel.ToString()` |
| Follow one batch through the channel | `ExportItemsAttemptCallback`, `ExportResponseCallback` |

## Next

[Using Elastic.Channels without Elasticsearch](standalone-channels.md) shows the same machinery driving a destination of your own.
