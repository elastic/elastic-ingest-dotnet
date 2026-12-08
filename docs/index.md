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

foreach (var product in products)
    channel.TryWrite(product);

await channel.WaitForDrainAsync(TimeSpan.FromSeconds(10), ctx);
```

The channel creates the templates and the index itself, once, before its first export. Call `await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure)` at startup to fail fast instead, and the channel skips its own. Set `BootstrapMethod = BootstrapMethod.None` when the templates are managed elsewhere: see [bootstrap](channels/composable-channel.md#bootstrap).

No template JSON, no bulk request assembly. From `[Index<Product>]` the channel works out that it writes to an index named `products`, which templates to create, and which bulk operation to use.

## How the pieces connect

```mermaid
flowchart LR
  subgraph mapping["Elastic.Mapping"]
    attrs["Field attributes on the document"]
    decl["Index, DataStream or WiredStream attribute on the context"]
  end
  subgraph ingest["Elastic.Ingest.Elasticsearch"]
    opts["IngestChannelOptions"]
    chan["IngestChannel"]
    resolved["Resolved from the mapping context:<br/>Target: index, data stream or wired stream<br/>Bootstrap: templates, ILM, lifecycle (a step plan)<br/>Alias: read and write aliases"]
  end
  subgraph es["Elasticsearch"]
    templates["Component and index templates"]
    bulk["_bulk API"]
  end
  attrs --> opts
  decl --> opts
  opts --> chan
  chan --> resolved
  opts --> templates
  chan --> bulk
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

::::{card-group}
:::{link-card}
title: Get started
link: /getting-started/index.md
description: Install, define a document, create your first channel.
:::
:::{link-card}
title: Write documents
link: /channels/index.md
description: Buffering, configuration, failure handling, and sending without a channel.
:::
:::{link-card}
title: Describe your data
link: /mapping/index.md
description: Field attributes, analysis, dynamic templates and how the mapping deploys.
:::
:::{link-card}
title: Choose where documents go
link: /index-management/index.md
description: Indices, rollover, data streams, Streams, TSDB and LogsDB.
:::
:::{link-card}
title: Keep an index in sync
link: /concepts/index.md
description: Targets, steps, workflows, and the helpers behind them.
:::
:::{link-card}
title: Enrich with AI
link: /ai-enrichment.md
description: Add LLM-generated fields after indexing.
:::
:::{link-card}
title: Recipes
link: /use-cases/index.md
description: End-to-end guides for common ingestion patterns.
:::
:::{link-card}
title: Operate and tune
link: /operate/index.md
description: Performance, troubleshooting and testing.
:::
:::{link-card}
title: How it works
link: /architecture/index.md
description: The design of the channel, its state machines and its trade-offs.
:::
:::{link-card}
title: Reference
link: /reference/index.md
description: Migration to 1.0, glossary, custom steps and serialization.
:::
::::
