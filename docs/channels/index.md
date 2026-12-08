---
navigation_title: Channels
---

# Channels

Channels handle the mechanics of getting your documents into Elasticsearch reliably: buffering, batching into `_bulk` requests, concurrent export, retries with backoff, and backpressure -- so you can focus on producing documents and let the channel handle delivery.

`IngestChannel<T>` is the primary channel type. It is composed from a [target, steps and an alias service](../concepts/index.md) and configures itself from the `ElasticsearchTypeContext` of your mapping context.

## Quick example

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
using var channel = new IngestChannel<Product>(options);

channel.TryWrite(new Product { Sku = "ABC", Name = "Widget" });
await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30), ctx);
```

## Read in this order

1. [Channel configuration](composable-channel.md): the options of a channel and how it configures itself from the mapping context
2. [Buffering and backpressure](buffering-and-backpressure.md): when a batch is sent, how many run at once, and what a full buffer does
3. [Failure handling](failure-handling.md): what is retried, what is rejected, how you find out, and why you drain before you dispose
4. [Dependency injection](dependency-injection.md): register channels with the container, drained when it is disposed
5. [Logging and diagnostics](logging-and-diagnostics.md) and [metrics](metrics.md): see what the channel does
6. [Bulk sender and pull ingestion](bulk-sender.md): send a batch or a finite sequence without a channel, or pull a sequence through one
7. [Direct write](direct-write.md): bypass buffering for a synchronous request and response
8. [Using Elastic.Channels without Elasticsearch](standalone-channels.md): build a channel for another destination

Coming from 0.x? The channels `DataStreamChannel`, `IndexChannel`, `CatalogIndexChannel` and `SemanticIndexChannel` are gone: see [removed channels](../reference/legacy-channels.md).

## Channel lifecycle

1. **Create**: instantiate with options (and optional `ElasticsearchTypeContext` for auto-configuration)
2. **Bootstrap**: the channel creates templates and indices itself, once, before its first export. Call `BootstrapElasticsearchAsync` at startup to fail fast instead, or set `BootstrapMethod.None` to leave them alone. See [bootstrap](composable-channel.md#bootstrap)
3. **Write**: use `TryWrite` (non-blocking) or `WaitToWriteAsync` (with backpressure) to buffer documents
4. **Drain**: call `WaitForDrainAsync` to flush all buffered documents. It also **completes the channel**: the inbound side is closed, so `TryWrite` and `WaitToWriteAsync` return `false` afterwards and the channel cannot be used for a second run. Drain once, at the end; create a new channel for the next run
5. **Alias** (optional): call `ApplyAliasesAsync` to swap aliases after indexing
6. **Rollover** (optional): call `RolloverAsync` to trigger manual index rollover
7. **Dispose**: the channel implements `IDisposable`

## Writing documents

| Method | Behavior |
|--------|----------|
| `TryWrite(doc)` | Non-blocking. Returns `false` if buffer is full. |
| `WaitToWriteAsync(doc, ctx)` | Async with backpressure. Blocks if buffer is full. |
| `TryWriteMany(docs)` | Non-blocking batch write. |
| `WaitToWriteManyAsync(docs, ctx)` | Async batch write with backpressure. |
| `DirectWriteAsync(docs, ctx)` | Bypasses buffering. Writes directly via `_bulk` and returns the response. |
| `DirectWriteAsync(docs, retries, backoff, ctx)` | Same as above, with automatic per-item retry for retryable failures. |
| `IngestAllAsync(source, maxConcurrency, ctx)` | Pulls a finite `IEnumerable` or `IAsyncEnumerable`, batches and exports it, and completes when every batch settled. |

Use `response.AllItemsPersisted()` to check that every item in a `BulkResponse` succeeded (2xx).

See [push model](../architecture/push-model.md) for details on buffering, batching, and concurrent export. See [direct write](direct-write.md) for the synchronous request/response pattern.
