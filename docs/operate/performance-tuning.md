---
navigation_title: Performance tuning
---

# Performance tuning

Most applications need no tuning: the defaults batch 1,000 documents or 5 seconds, run as many exports as the buffers allow (up to 128), and slow down when the cluster pushes back. Tune when the [metrics](../channels/metrics.md) say the channel is the bottleneck, not before.

## Find the bottleneck first

| You see | It means | Look at |
|---------|----------|---------|
| `items.pending` keeps growing and `writes.blocked` rises | Producers outrun the exports | Concurrency and batch size (below) |
| `exports.target` is below `ExportMaxConcurrency` and `exports.target.changes{direction="decrease"}` rises | The cluster is pushing back (429s or retryable failures) | The cluster, not the client. See [troubleshooting](troubleshooting.md#429-and-retries) |
| `exports.inflight` sits at the target and `export.duration` is high | Each request takes long | Batch size, byte budget, cluster load |
| `buffer.duration` is high with low `export.items` | Batches wait for the lifetime, not the size | `OutboundBufferMaxLifetime`, or a producer that is simply slow |
| `items.ended{end="exhausted"}` or `abandoned` is not zero | Documents were given up on or lost | [Failure handling](../channels/failure-handling.md) |

## The model

An export holds its slot for the whole request, so throughput is about `slots x batch size / latency`. A client with 4 slots, 1,000 documents per batch and 50 ms of latency tops out around 80,000 documents a second, however many cores it has. The client's cores are not the limit until the latency is a few milliseconds.

That is why the default number of slots comes from the buffer sizes (`InboundBufferMaxSize / OutboundBufferMaxSize`, at most 128) and not from the processor count. The numbers behind this are in [where the complexity is](../architecture/complexity-findings.md#export-concurrency). They came from a server that answers after a fixed delay and does no work, so they are an upper bound: the real limit is the write thread pool of your cluster and its 429 answers, which [adaptive concurrency](../architecture/adaptive-concurrency.md) follows for you.

## The knobs

| Option | Default | Raise it to | Lower it to |
|--------|---------|-------------|-------------|
| `OutboundBufferMaxSize` | 1,000 | send fewer, larger requests | cut latency or request size |
| `OutboundBufferMaxBytes` (`netstandard2.1`, `net8.0`+) | not set | allow bigger request bodies | cap the request body when document sizes vary |
| `OutboundBufferMaxLifetime` | 5 s (minimum 1 s) | batch more when traffic is thin | see documents sooner |
| `ExportMaxConcurrency` | `min(InboundBufferMaxSize / OutboundBufferMaxSize, 128)` | keep a slow or distant cluster busy | protect a small cluster |
| `InboundBufferMaxSize` | 100,000 | ride out bursts, at the price of memory | bound memory |
| `AdaptiveConcurrency` | on (`Min` 1, halves on pushback, +1 per 10 clean exports) | n/a | `null` to hold the number fixed |
| `SharedExportLimiter` | none | n/a | share a total across channels |

Change one at a time and watch the metrics. For what each does, see [buffering and backpressure](../channels/buffering-and-backpressure.md).

## Recipes

**Bulk load of a large data set.** Raise the batch size and the slots, and use the pull API so the source is read only as fast as it is sent:

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    BufferOptions =
    {
        OutboundBufferMaxSize = 5_000,
        ExportMaxConcurrency = 16,
        OutboundBufferMaxBytes = 50 * 1024 * 1024
    }
};
using var channel = new IngestChannel<Product>(options);
var result = await channel.IngestAllAsync(products);   // returns when every batch settled
```

**A service that must not use much memory.** Lower `InboundBufferMaxSize`, set a byte budget, and decide what a full buffer does: `Wait` slows the producer, `DropWrite` loses documents and calls `BufferItemDropped`.

**Several channels, one cluster.** Give them one `ExportConcurrencyLimiter` so their limits do not add up (see [export concurrency](../architecture/export-concurrency.md)). The two channels of an incremental sync can share one through `ConfigurePrimary` and `ConfigureSecondary`.

**Documents that rarely change.** Put `[ContentHash]` on the document type. The workflows compare the stored hash with the new one, and a document that matches is only touched (its batch date is stamped) instead of rewritten. `ForceReindex` replaces everything once.

## Measuring

The `benchmarks/` folder holds the benchmarks that the numbers in these docs came from:

```shell
dotnet run -c Release --project benchmarks/Elastic.Ingest.Elasticsearch.Benchmarks -- --channel --short
```

The options are `--channel` (the channel machinery with a no-op export), `--retry-buffer` (the step that picks documents to retry), `--bulk-sender`, `--item-identity` and `--bulk-ingestion`. `Elastic.Ingest.Elasticsearch.HttpBenchmarks` runs the channel against a local HTTP server that answers after a delay you choose, to see how throughput follows the slots.

Allocations are the stable number. The time column of a short run is noisy, so compare allocated bytes and use a full run before you quote times.

## Next

[Troubleshooting](troubleshooting.md) for when the numbers look fine and the documents are still missing.
