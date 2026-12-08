---
navigation_title: Logging and diagnostics
---

# Logging and diagnostics

A channel works on its own threads, so you learn what it does from three places: callbacks you wire to your logger, the state of the channel itself, and OpenTelemetry compatible metrics.

## Logging with `ILogger`

The channels do not depend on `Microsoft.Extensions.Logging`. You connect them by setting callbacks on the options, so you decide what is logged, at which level and with which fields:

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

What each of them tells you, and when an outcome ends in a callback, is in [failure handling](failure-handling.md). Callbacks run on the channel's threads: keep them short and never throw from one.

For tracing the machinery itself, `IChannelCallbacks` has hooks for the moments of a document's journey: `PublishToInboundChannelCallback` and its failure twin, `PublishToOutboundChannelCallback`, `ExportItemsAttemptCallback` (attempt number and item count), `ExportResponseCallback` (the response and the size of the buffer) and `ExportBufferCallback` (a buffer was flushed and is done). They are cheap to leave unset.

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
| Know that a document was lost, and which | `ExportMaxRetriesCallback`, `ServerRejectionCallback` |
| Know how many documents a dispose lost | `ItemsAbandonedCallback` |
| Alert on a growing backlog or on pushback | [metrics](metrics.md) |
| Look at a channel in a debugger or a log line | `channel.ToString()` |
| Follow one batch through the channel | `ExportItemsAttemptCallback`, `ExportResponseCallback` |

## Next

[Using Elastic.Channels without Elasticsearch](standalone-channels.md) shows the same machinery driving a destination of your own.
