---
navigation_title: Removed channels
---

# Removed channels: migrating to 1.0

`IndexChannel<T>`, `DataStreamChannel<T>`, `CatalogIndexChannel<T>` and `SemanticIndexChannel<T>` (with their options, `IndexIngestStrategy` and `CatalogIngestStrategy`) are removed in 1.0. `IngestChannel<T>` with an `ElasticsearchTypeContext` is the one channel for the Elasticsearch targets. This page shows how to move each one.

The channel writes where its type context says. The context comes from the mapping source generator (`[ElasticsearchMappingContext]` with `[Index<T>]` or `[DataStream<T>]`), or from an `ElasticsearchTypeContext` you build yourself.

## DataStreamChannel -> IngestChannel

::::{tab-set}
:group: port
:::{tab-item} Before (0.x)
:sync: before
```csharp
var channel = new DataStreamChannel<LogEvent>(
    new DataStreamChannelOptions<LogEvent>(transport)
    {
        DataStream = new DataStreamName("logs", "myapp", "default")
    }
);
```
:::
:::{tab-item} After (1.0)
:sync: after
```csharp
[ElasticsearchMappingContext]
[DataStream<LogEvent>(Type = "logs", Dataset = "myapp", Namespace = "default")]
public static partial class LogContext;

var options = new IngestChannelOptions<LogEvent>(transport, LogContext.LogEvent.Context);
using var channel = new IngestChannel<LogEvent>(options);
```
:::
::::

The channel creates the data stream templates during bootstrap.

## IndexChannel and CatalogIndexChannel -> IngestChannel

::::{tab-set}
:group: port
:::{tab-item} Before (0.x)
:sync: before
```csharp
var channel = new IndexChannel<Product>(
    new IndexChannelOptions<Product>(transport)
    {
        IndexFormat = "products-{0:yyyy.MM.dd}",
        TimestampLookup = p => p.UpdatedAt,
        BulkOperationIdLookup = p => p.Sku
    }
);
```
:::
:::{tab-item} After (1.0)
:sync: after
```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products", DatePattern = "yyyy.MM.dd")]
public static partial class ProductContext;

var options = new IngestChannelOptions<Product>(transport, ProductContext.Product.Context);
using var channel = new IngestChannel<Product>(options);
```
:::
::::

| Was | Is |
|---|---|
| `IndexFormat` | `Name` and `DatePattern` of `[Index<T>]` |
| `BulkOperationIdLookup` | `[Id]` on the document: an `index` operation with that `_id` instead of `create` |
| `ScriptedHashBulkUpsertLookup` | `[ContentHash]` on the document: the scripted hash upsert, and hash based reuse of the index |
| catalog aliases | `WriteAlias` and `ReadAlias` of `[Index<T>]` |

Without `[Id]` the channel sends `create` operations.

## What 1.0 does not carry over

- `TimestampLookup` and `IndexOffset`: the index name no longer follows a per document timestamp. A date pattern rolls the index per run (see the orchestrators).
- `BulkUpsertLookup` (a partial `update` per document) and `OperationMode`: a document is created, or indexed when it has an `[Id]`.
- A format lambda for the index name: the name is the context's `WriteTarget` with its date pattern.

If you need one of these, open an issue with the use case.

## SemanticIndexChannel -> IngestChannel

The channel created the inference endpoint itself before it bootstrapped. In 1.0 you create it with `InferenceEndpointStep` in the bootstrap plan:

```csharp
var bootstrap = StepPlan.Create(BootstrapKeys.Available,
[
    new InferenceEndpointStep("my-elser-endpoint", numThreads: 2),
    new ComponentTemplateStep(),
    new IndexTemplateStep()
]);
var strategy = IngestStrategy.Index<Article>(MyContext.Article.Context, bootstrap);
var options = new IngestChannelOptions<Article>(transport, strategy, MyContext.Article.Context);
using var channel = new IngestChannel<Article>(options);
```

## Bootstrap in a constructor

A logging integration that bootstrapped from the channel's constructor needs no call: the constructor starts nothing, and the export loop bootstraps once before the first export while writes buffer. Set `BootstrapMethod = BootstrapMethod.None` for a channel that must not bootstrap.
