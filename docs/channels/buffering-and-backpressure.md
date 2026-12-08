---
navigation_title: Buffering and backpressure
---

# Buffering and backpressure

A channel sits between the code that produces documents and the cluster that stores them. It accepts a write at once, collects documents into batches, sends the batches, and slows the producers down when the cluster cannot keep up. This page is about the knobs. [Push model](../architecture/push-model.md) is about the design.

## When a batch is sent

A batch goes out when the first of these happens:

| Trigger | Option | Default |
|---------|--------|---------|
| The batch holds this many documents | `OutboundBufferMaxSize` | 1,000 |
| The oldest document in the batch has waited this long | `OutboundBufferMaxLifetime` | 5 seconds (a value under one second is rounded up to one) |
| The batch body would pass this many bytes (`netstandard2.1` and `net8.0` or later) | `OutboundBufferMaxBytes` | not set |

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    BufferOptions =
    {
        OutboundBufferMaxSize = 5_000,
        OutboundBufferMaxLifetime = TimeSpan.FromSeconds(2),
        OutboundBufferMaxBytes = 50 * 1024 * 1024
    }
};
```

A byte budget matters when documents vary a lot in size: a fixed count can produce a request body larger than the cluster accepts. With the budget set, a batch is cut into several `_bulk` requests of at most that size. A document that is larger than the budget on its own is sent alone, and `ItemExceedsBytesBudgetCallback` tells you which one.

## How many batches run at once

`ExportMaxConcurrency` is the number of `_bulk` requests in flight. When you do not set it, it is the smaller of `InboundBufferMaxSize / OutboundBufferMaxSize` and 128. A request holds its slot until the cluster answers, so a slow or distant cluster needs a higher number to stay busy.

Two things lower the number for you:

- **Adaptive concurrency**, on by default, backs off while the cluster pushes back (429 or retryable failures) and climbs back one step after ten clean exports. See [adaptive concurrency](../architecture/adaptive-concurrency.md). Set `BufferOptions.AdaptiveConcurrency = null` to keep the number fixed.
- **A shared limiter**: give several channels one `ExportConcurrencyLimiter` through `BufferOptions.SharedExportLimiter` and they share a total. `ExportGuaranteedSlots` (default 1) keeps a slot free for each channel. See [export concurrency](../architecture/export-concurrency.md).

## Writing: the four calls

| Call | When the buffer is full (mode `Wait`) |
|------|-------------------------|
| `TryWrite(doc)` | Returns `false` at once. Nothing waits. |
| `TryWriteMany(docs)` | Returns `false` unless every document was accepted. |
| `WaitToWriteAsync(doc, ctx)` | Waits, up to about a second in all, for room, then writes. |
| `WaitToWriteManyAsync(docs, ctx)` | The same for each document of the sequence. |

All of them return `false`, without throwing, once the channel is completed (after `WaitForDrainAsync`) or disposed.

Use `TryWrite` where blocking is not allowed, such as a logging call, and look at the return value. Use `WaitToWriteAsync` in a loop that reads from a source: it makes the loop run at the speed of the cluster.

## When the inbound buffer fills up

The inbound buffer holds `InboundBufferMaxSize` documents (default 100,000). What happens at the limit is `BoundedChannelFullMode`:

| Mode | Behaviour |
|------|-----------|
| `Wait` (default) | The write waits for room. Memory grows with the backlog, and a producer that outruns the cluster is slowed down. |
| `DropWrite` | The document is dropped, and `BufferItemDropped` is called with it. The write call itself reports success, so count the drops in the callback. Memory stays flat and data can be lost. |

`WaitToWriteAsync` starts waiting a little before the buffer is full, when the documents in flight come within a drain batch of the limit, so producers are slowed before the channel is completely full.

Watch the backlog and the waits with the metrics `elastic.channels.items.pending` and `elastic.channels.writes.blocked`. See [metrics](metrics.md).

## Short-lived and long-lived channels

A **long-lived** channel (a service that ingests all day) is created once. Write continuously, and call `WaitForDrainAsync` only on shutdown. Raise `InboundBufferMaxSize` and `ExportMaxConcurrency` for throughput.

A **short-lived** channel (an import job) is created, written to, drained and disposed. The defaults suit most sizes. Always drain before you dispose: `Dispose` is not a flush, and documents still buffered are lost. See [failure handling](failure-handling.md).

## Next

[Failure handling](failure-handling.md) covers what happens to a document the cluster rejects.
