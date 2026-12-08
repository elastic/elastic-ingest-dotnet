---
navigation_title: Without Elasticsearch
---

# Using Elastic.Channels without Elasticsearch

`Elastic.Channels` is the buffering, batching, concurrency and retry machinery without any destination in it. `IngestChannel<T>` is one channel built on it. You can build another for any place that takes batches: a queue, a file, another HTTP API.

```shell
dotnet add package Elastic.Channels
```

The package targets `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0` and `net11.0` and does not depend on `Elastic.Transport`.

## What you write

Derive from `BufferedChannelBase<TOptions, TEvent, TResponse>` and implement one method, `ExportAsync`, which sends one batch and returns whatever the destination answered. The options type derives from `ChannelOptionsBase<TEvent, TResponse>`.

```csharp
public class AuditOptions : ChannelOptionsBase<AuditEvent, HttpResponseMessage>;

public class AuditChannel(AuditOptions options, HttpClient http)
    : BufferedChannelBase<AuditOptions, AuditEvent, HttpResponseMessage>(options)
{
    protected override async Task<HttpResponseMessage> ExportAsync(ArraySegment<AuditEvent> buffer, CancellationToken ctx = default)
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

Use it like any channel:

```csharp
var options = new AuditOptions
{
    BufferOptions = { OutboundBufferMaxSize = 500, ExportMaxConcurrency = 4 },
    ExportMaxRetriesCallback = events => logger.LogError("Lost {Count} audit events", events.Count)
};
using var channel = new AuditChannel(options, http);

channel.TryWrite(new AuditEvent("login", userId));
await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30));
```

You get everything in [buffering and backpressure](buffering-and-backpressure.md), the retry loop and callbacks of [failure handling](failure-handling.md), the [metrics](metrics.md) and `IngestAllAsync` for pulling a finite sequence through the channel.

## Choosing which events to retry

`RetryBuffer` is called with the response of each export and returns the events to send again. It runs up to `ExportMaxRetries` times, with `ExportBackoffPeriod` between the attempts. An export that throws is not retried unless `BufferOptions.ExportRetryOnException` says so for that exception.

When the destination answers a bulk request item by item, derive from `ResponseItemsBufferedChannelBase` instead. You say how to match a response to the events (`Zip`), which items to retry (`RetryEvent`) and which to reject (`RejectEvent`), and the base class runs the matching and the retry loop. `IngestChannelBase` is built on it.

## Testing a channel

The clock of a channel is `BufferOptions.TimeProvider`, so a test controls time with a `FakeTimeProvider`. See [testing your ingest code](../operate/testing.md).

## Next

[Describe your data](../mapping/index.md) turns to the other half of the library: how a document type becomes an Elasticsearch mapping.
