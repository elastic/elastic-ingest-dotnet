# Elastic.Channels

A buffering, batching `ChannelWriter` for high-throughput pipelines: producers write one item at a time and never wait on the destination, the channel collects the items into batches, sends the batches concurrently, retries what failed and pushes back when the destination cannot keep up.

It has no destination in it. You write one method, `ExportAsync`, that sends one batch anywhere (a queue, a file, an HTTP API), and the channel does the rest. [`Elastic.Ingest.Elasticsearch`](https://www.nuget.org/packages/Elastic.Ingest.Elasticsearch) is a channel built on it for Elasticsearch, and installs this package as a dependency. Install `Elastic.Channels` on its own to build a channel for something else.

```shell
dotnet add package Elastic.Channels
```

The package targets `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0` and `net11.0`. It depends on no HTTP client and not on `Elastic.Transport`.

## A channel in twenty lines

Derive from `BufferedChannelBase<TOptions, TEvent, TResponse>` and implement `ExportAsync`. The options derive from `ChannelOptionsBase<TEvent, TResponse>`. `TResponse` is whatever the destination answers; it needs a public parameterless constructor.

```csharp
using System.Net;
using System.Net.Http.Json;
using Elastic.Channels;
using Elastic.Channels.Buffers;

public record AuditEvent(string Action, string UserId);

public class AuditOptions : ChannelOptionsBase<AuditEvent, HttpResponseMessage>;

public class AuditChannel(AuditOptions options, HttpClient http)
    : BufferedChannelBase<AuditOptions, AuditEvent, HttpResponseMessage>(options)
{
    protected override async Task<HttpResponseMessage> ExportAsync(
        ArraySegment<AuditEvent> buffer, CancellationToken ctx = default)
    {
        var body = JsonContent.Create(buffer.ToArray());
        return await http.PostAsync("https://audit.example.com/events", body, ctx);
    }

    // Which events to send again. The default sends none.
    protected override ArraySegment<AuditEvent> RetryBuffer(
        HttpResponseMessage response, ArraySegment<AuditEvent> currentBuffer, IWriteTrackingBuffer statistics) =>
        response.StatusCode == HttpStatusCode.TooManyRequests ? currentBuffer : ArraySegment<AuditEvent>.Empty;
}
```

Write to it from any number of threads, and drain it before you stop:

```csharp
var options = new AuditOptions
{
    BufferOptions = { OutboundBufferMaxSize = 500, ExportMaxConcurrency = 4 },
    ExportMaxRetriesCallback = events => logger.LogError("Lost {Count} audit events", events.Count)
};
using var channel = new AuditChannel(options, http);

channel.TryWrite(new AuditEvent("login", userId));              // returns at once

await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30));      // on shutdown
```

`Dispose` is not a flush: items still buffered when you dispose are lost (and counted by `ItemsAbandonedCallback`). Drain first.

## How it works

```
TryWrite ─▶ inbound buffer ─▶ batch ─▶ export (up to N at once) ─▶ ExportAsync ─▶ RetryBuffer ─┐
              (bounded)       count / age / bytes                                        ▲        │
                                                                                         └────────┘ up to ExportMaxRetries
```

A batch is sent when the first of these happens:

| Trigger | Option | Default |
|---|---|---|
| The batch holds this many items | `OutboundBufferMaxSize` | 1,000 |
| The oldest item has waited this long | `OutboundBufferMaxLifetime` | 5 seconds (minimum 1 second) |
| The batch passes this many serialized bytes (`netstandard2.1`, `net8.0` and later) | `OutboundBufferMaxBytes` | not set |

The byte budget is for destinations that serialize items themselves, such as Elasticsearch channels, which cut a batch into several requests at the budget. `ItemExceedsBytesBudgetCallback` reports an item that is larger than the budget on its own.

## Ways to write

| Call | When you use it |
|---|---|
| `TryWrite(item)`, `TryWriteMany(items)` | Blocking is not allowed, for example a logging call. Returns `false` when the inbound buffer is full or the channel is completed. |
| `WaitToWriteAsync(item)`, `WaitToWriteManyAsync(items)` | A loop that reads from a source. It waits for room, so the loop runs at the speed of the destination. |
| `IngestAllAsync(source)` | A finite `IEnumerable` or `IAsyncEnumerable` to send once. It pulls, batches, retries and returns an `IngestAllResult` (read, batches, items whose retries ran out) when every batch settled. It bypasses the inbound buffer, and `maxConcurrency: 1` keeps the order. |

All of them return `false` rather than throw once the channel is completed or disposed.

## Backpressure

The inbound buffer holds `InboundBufferMaxSize` items (default 100,000). When it is full, `BoundedChannelFullMode` decides:

- `Wait` (default): a write waits for room. Memory grows with the backlog, and a producer that outruns the destination is slowed down.
- `DropWrite`: the item is dropped and `BufferItemDropped` is called with it. Memory stays flat and data can be lost.

## Concurrency

`ExportMaxConcurrency` is the number of exports in flight. When it is not set, it is the smaller of `InboundBufferMaxSize / OutboundBufferMaxSize` and 128.

- **Adaptive concurrency** is on by default: the channel backs off while the destination pushes back (retryable results) and climbs back one step after ten clean exports. Set `BufferOptions.AdaptiveConcurrency = null` for a fixed number.
- **A shared limiter**: give several channels one `ExportConcurrencyLimiter` through `BufferOptions.SharedExportLimiter` and they share a total number of exports. `ExportGuaranteedSlots` (default 1) keeps a slot free for each channel.

## Retries and failure

`RetryBuffer` receives the response of each export and returns the items to send again. The channel sends them again after `ExportBackoffPeriod` (2, 4, 6 seconds by default), at most `ExportMaxRetries` times (default 3). Items that are still failing after the last retry are given to `ExportMaxRetriesCallback`.

An export that throws is not retried, unless `ExportRetryOnException` returns `true` for the exception. `ExportExceptionCallback` sees every exception.

When the destination answers item by item, as a bulk API does, derive from `ResponseItemsBufferedChannelBase` instead. You say how to match a response to the items, which to retry and which to reject, and the base class runs the rest.

## Callbacks

Every point of the lifecycle has a callback on the options, all optional: `ExportBufferCallback` (a buffer was flushed), `ExportRetryCallback`, `ExportMaxRetriesCallback`, `ExportExceptionCallback`, `ExportResponseCallback`, `BufferItemDropped`, `ItemsAbandonedCallback`, `ItemExceedsBytesBudgetCallback`, and one for each step of the pipeline (`PublishToInboundChannelCallback`, `OutboundChannelStartedCallback`, and so on).

## Metrics

Set `EnableMetrics = true` on the options to publish OpenTelemetry compatible metrics from the `Elastic.Channels` meter, such as `elastic.channels.items.published`, `items.pending`, `exports`, `export.duration` and `writes.blocked`. They are off by default, and a channel that does not ask for them does no extra work.

```csharp
services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Elastic.Channels"));
```

## Testing

All timing in a channel goes through `BufferOptions.TimeProvider`. A test passes a `FakeTimeProvider` and moves time by hand instead of waiting: no `Task.Delay`, no flaky tests. `BufferOptions.WaitHandle` is signalled after every flush.

## Documentation

Full documentation: **<https://elastic.github.io/elastic-ingest-dotnet/>**

- [Without Elasticsearch](https://elastic.github.io/elastic-ingest-dotnet/channels/standalone-channels): building your own channel
- [Buffering and backpressure](https://elastic.github.io/elastic-ingest-dotnet/channels/buffering-and-backpressure): every knob above
- [Failure handling](https://elastic.github.io/elastic-ingest-dotnet/channels/failure-handling): what happens to an item that is rejected or runs out of retries
- [Metrics](https://elastic.github.io/elastic-ingest-dotnet/channels/metrics): every instrument and how to read it
- [Architecture](https://elastic.github.io/elastic-ingest-dotnet/architecture/): the two-stage pipeline, adaptive concurrency and the channel lifecycle
