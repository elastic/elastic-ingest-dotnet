---
navigation_title: Choosing a layout
---

# Choosing a layout

A **layout** is the shape of the storage behind a mapping context: one fixed index, indices that rotate behind an alias, a data stream, or a stream that Elasticsearch manages. You choose it with the attribute on the mapping context (`[Index<T>]`, `[DataStream<T>]`, `[WiredStream<T>]`) and a few options on it. This page helps you pick. The pages after it describe each one.

## Start with the data

Answer these questions in order. The first yes is your layout.

```mermaid
flowchart TD
  q1{"Is the data append-only<br/>and ordered by time?"}
  q1 -->|No| q2{"Is the whole data set<br/>re-sent on a schedule?"}
  q1 -->|Yes| q3{"Do you want Elasticsearch<br/>to own templates and lifecycle?<br/>(serverless, Streams)"}
  q2 -->|No| single["Single index<br/>[Index&lt;T&gt;]"]
  q2 -->|Yes| sync["Index behind aliases<br/>+ a workflow"]
  q3 -->|Yes| wired["Wired stream<br/>[WiredStream&lt;T&gt;]"]
  q3 -->|No| q4{"Metrics with dimensions?"}
  q4 -->|Yes| tsdb["Data stream, TSDB mode"]
  q4 -->|No| q5{"Log storage cost matters?"}
  q5 -->|Yes| logsdb["Data stream, LogsDB mode"]
  q5 -->|No| ds["Data stream<br/>[DataStream&lt;T&gt;]"]
```

## What each choice means

| Layout | Pick it when | You get | Read |
|--------|--------------|---------|------|
| **Single index** | The data fits in one index, is updated in place by `[Id]`, and does not need rotation | One index, component and index templates, upserts | [Single index](single-index.md) |
| **Index behind aliases** | Every run re-sends the data, or the mapping changes and you must swap in a new index without downtime | A write alias and a search alias that move to a new index after indexing | [Rollover](rollover/index.md), then [incremental sync](../orchestration/incremental-sync.md) |
| **Data stream** | Logs, events or metrics that are only ever appended | `create` operations, automatic rollover, lifecycle, the `{type}-{dataset}-{namespace}` name | [Data streams](data-streams.md) |
| **Data stream, TSDB mode** | Metrics with dimension fields | Time-series storage optimizations | [TSDB](tsdb.md) |
| **Data stream, LogsDB mode** | Large volumes of logs | Synthetic `_source` and automatic field mapping | [LogsDB](logsdb.md) |
| **Wired stream** | Serverless or Streams, ECS or OTel shaped logs, no templates of your own | Elasticsearch owns templates, routing and retention; bootstrap does nothing | [Wired streams](wired-streams.md), [ECS and OTel endpoints](ecs-and-otel-endpoints.md) |
| **Classic stream** | You want Kibana Streams on top of data streams you own | A data stream that Kibana shows as a classic stream | [Streams](streams.md) |

### How each one is declared

The layout is the attribute on the mapping context. The document type and the channel code stay the same.

::::{tab-set}
:group: layout
:::{tab-item} Index
:sync: index
```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
public static partial class MyContext;
```
:::
:::{tab-item} Data stream
:sync: data-stream
```csharp
[ElasticsearchMappingContext]
[DataStream<LogEntry>(Type = "logs", Dataset = "myapp", Namespace = "production")]
public static partial class MyContext;
```
:::
:::{tab-item} TSDB
:sync: tsdb
```csharp
[ElasticsearchMappingContext]
[DataStream<MetricEvent>(
    Type = "metrics",
    Dataset = "myapp",
    Namespace = "production",
    DataStreamMode = DataStreamMode.Tsdb)]
public static partial class MetricsContext;
```
:::
:::{tab-item} Wired stream
:sync: wired
```csharp
[ElasticsearchMappingContext]
[WiredStream<LogEntry>(
    Type = "logs",
    Dataset = "myapp",
    IngestEndpoint = WiredStreamIngestEndpoint.LogsEcs)]
public static partial class WiredContext;
```
:::
::::

## Then choose how it rotates and expires

Rotation and retention are separate from the layout. For an index behind aliases:

| You want | Use |
|----------|-----|
| To swap indices when your code says so | [Manual alias](rollover/manual-alias.md) |
| To roll over on age, size or document count, called from your code | [Rollover API](rollover/rollover-api.md) |
| Automatic multi-phase lifecycle on a self-managed cluster | [ILM managed](rollover/ilm-managed.md) |
| Retention only, on serverless or a new project | [Data stream lifecycle](rollover/data-stream-lifecycle.md) |

For ILM against data stream lifecycle, see [ILM and data stream lifecycle](ilm-and-lifecycle.md).

## Constraints that decide it

- **Serverless:** ILM is not available. Use data stream lifecycle, or a wired stream.
- **Updates and upserts** need an `[Id]` on the document and an index. A data stream accepts only appends.
- **`[Timestamp]` is required** on the document of a data stream, and TSDB mode needs at least one `[Dimension]` field.
- **Changing a mapping** of an index that already holds data is handled by the alias workflows (a new index is created, filled and swapped in) and not by a single index, whose mapping can only be extended in place.

## Next

Pick the page of your layout from the table. When you have chosen one and need more than the defaults, [keep an index in sync](../concepts/index.md) explains targets, steps and workflows.
