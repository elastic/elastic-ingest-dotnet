---
navigation_title: Channels
---

# Channels

Channels handle the mechanics of getting your documents into Elasticsearch reliably: buffering, batching into `_bulk` requests, concurrent export, retries with backoff, and backpressure -- so you can focus on producing documents and let the channel handle delivery.

`IngestChannel<T>` is the primary channel type. It uses a [composable strategy pattern](../concepts/index.md) for all behaviors and auto-configures from `ElasticsearchTypeContext` when available.

## Quick example

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
using var channel = new IngestChannel<Product>(options);

await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

channel.TryWrite(new Product { Sku = "ABC", Name = "Widget" });
await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30), ctx);
```

## Topics

- [Channel configuration](composable-channel.md): options, buffer configuration, strategies, callbacks
- [Direct write](direct-write.md): bypass buffering for synchronous request/response writes
- [Bulk sender and pull ingestion](bulk-sender.md): send a batch or a finite sequence without a channel, or pull a sequence through one
- [Removed channels](legacy-channels.md): migration guide for `DataStreamChannel`, `IndexChannel`, `CatalogIndexChannel`, and `SemanticIndexChannel`

## Channel lifecycle

1. **Create**: instantiate with options (and optional `ElasticsearchTypeContext` for auto-configuration)
2. **Bootstrap**: call `BootstrapElasticsearchAsync` to create templates and indices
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
