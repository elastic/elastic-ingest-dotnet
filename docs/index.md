# Elastic.Ingest.Elasticsearch

Write documents to Elasticsearch from .NET. You declare what a document looks like and where it goes. The library batches the documents into `_bulk` requests, sends them concurrently, retries what the cluster rejects, applies backpressure when it is overloaded, and creates the templates and indices the documents need.

## Why this library?

The `_bulk` API is the fast path for writing documents, but using it well takes work. You need to batch documents, handle backpressure, retry transient failures with a backoff, manage component and index templates, and coordinate lifecycle policies, all while keeping your application responsive. `Elastic.Ingest.Elasticsearch` does that for you.

## A 30-second example

**1. Define a document and its Elasticsearch mapping:**

```csharp
public class Product
{
    [Keyword]
    public string Sku { get; set; }

    [Text]
    public string Name { get; set; }

    [Keyword]
    public string Category { get; set; }
}
```

**2. Declare a mapping context:**

```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
public static partial class MyContext;
```

**3. Create a channel and write documents:**

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(new Uri("http://localhost:9200"))
);

var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
using var channel = new IngestChannel<Product>(options);

await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

foreach (var product in products)
    channel.TryWrite(product);

await channel.WaitForDrainAsync(TimeSpan.FromSeconds(10), ctx);
```

No template JSON, no bulk request assembly. From `[Index<Product>]` the channel works out that it writes to an index named `products`, which templates to create, and which bulk operation to use.

## How the pieces connect

```
  Elastic.Mapping                Elastic.Ingest.Elasticsearch          Elasticsearch
  ──────────────                 ────────────────────────────          ──────────────
  Document attributes     →     IngestChannelOptions               →  Component templates
  [Index<>] declaration          ↓                                    Index templates
  [DataStream<>]               IngestChannel                       →  _bulk API
  [WiredStream<>]                ↓
                               Resolved from the mapping context:
                                 • Target     → index / data stream / wired stream
                                 • Bootstrap  → templates, ILM, lifecycle (a step plan)
                                 • Alias      → read and write aliases
```

The attributes on your document class describe the fields. The `[Index<T>]`, `[DataStream<T>]` or `[WiredStream<T>]` attribute on the mapping context says where the documents go. The channel reads that context and resolves the rest.

## The packages

| Package | What it is for |
|---------|----------------|
| `Elastic.Ingest.Elasticsearch` | Channels, targets, steps and workflows for Elasticsearch. Start here. |
| `Elastic.Mapping` | Attributes and the source generator for mappings, settings and analysis (comes with the package above) |
| `Elastic.Channels` | The buffered channel for any destination, with no Elasticsearch in it |
| `Elastic.Ingest.Transport` | Channels on `Elastic.Transport` (comes with the package above) |

[Install and packages](getting-started/install-and-packages.md) says which package you need and which frameworks it supports.

## Where to go next

The documentation is a path. Read it top to bottom, or jump to the part you need.

1. **[Get started](getting-started/index.md)**: install, define a document, create your first channel.
2. **[Write documents](channels/index.md)**: buffering, configuration, failure handling, and sending without a channel.
3. **[Describe your data](mapping/index.md)**: field attributes, analysis, dynamic templates and how the mapping deploys.
4. **[Choose where documents go](index-management/index.md)**: indices, rollover, data streams, Streams, TSDB and LogsDB.
5. **[Keep an index in sync](concepts/index.md)**: targets, steps, workflows, and the helpers behind them.
6. **[Enrich with AI](ai-enrichment.md)**: add LLM-generated fields after indexing.
7. **[Recipes](use-cases/index.md)**: end-to-end guides for common ingestion patterns.
8. **[Operate and tune](operate/index.md)**: performance, troubleshooting and testing.
9. **[How it works](architecture/index.md)**: the design of the channel, its state machines and its trade-offs.
10. **[Reference](reference/index.md)**: migration to 1.0, glossary, custom steps and serialization.
