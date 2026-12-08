---
navigation_title: Index management
---

# Index management

Elastic.Ingest.Elasticsearch supports several index layouts. The right choice depends on your data pattern, whether you need rollover, and whether you're running on serverless or self-managed Elasticsearch. Start with [choosing a layout](choosing-a-layout.md): a few questions about your data that end in one of the pages below.

## Decision matrix

| Use case | Layout | Serverless? | Guide |
|----------|----------|-------------|-------|
| Simple fixed index | Single index | Yes | [Single index](single-index.md) |
| Alias-based rotation | Manual alias swap | Yes | [Manual alias](rollover/manual-alias.md) |
| Condition-based rotation | Rollover API | Yes | [Rollover API](rollover/rollover-api.md) |
| Automatic lifecycle | ILM managed | No | [ILM managed](rollover/ilm-managed.md) |
| Simplified lifecycle | Data stream lifecycle | Yes | [Data stream lifecycle](rollover/data-stream-lifecycle.md) |
| Append-only time-series | Data streams | Yes | [Data streams](data-streams.md) |
| Kibana classic stream | Data streams | Yes | [Streams](streams.md) |
| Kibana wired stream | Wired Streams | Yes | [Wired streams](wired-streams.md) |
| ECS / OTel wired ingest | Wired Streams (`logs.ecs` / `logs.otel`) | Yes | [ECS and OTel endpoints](ecs-and-otel-endpoints.md) |
| TSDB metrics | TSDB mode | Yes | [TSDB](tsdb.md) |
| Log storage optimization | LogsDB | Yes | [LogsDB](logsdb.md) |

## EntityTarget

The target-specific attribute on your mapping context (`[Index<T>]`, `[DataStream<T>]`, `[WiredStream<T>]`) controls which index layout the channel uses:

| EntityTarget | Description | Bootstrap |
|---|---|---|
| `Index` | Traditional Elasticsearch index. Supports updates, upserts, aliases. | Component + index templates |
| `DataStream` | Append-only data stream. Automatic rollover and lifecycle. Maps to Kibana **classic** streams. | Component + data stream templates |
| `WiredStream` | Managed wired ingest (`logs` / `logs.ecs` / `logs.otel`). No local bootstrap. | No-op |

## How bootstrap works

When the channel bootstraps (before its first export, or when you call `BootstrapElasticsearchAsync`), it runs the steps of its bootstrap plan in order:

1. **ComponentTemplateStep**: creates settings and mappings component templates, computes a content hash
2. **IndexTemplateStep** or **DataStreamTemplateStep**: creates the index template referencing the component templates
3. Optional steps: `IlmPolicyStep`, `InferenceEndpointStep` (data retention is an argument of `DataStreamTemplateStep`)

If the index template already exists with the same content hash, the PUT is skipped entirely. This makes bootstrap safe to call on every startup.

## Read in this order

1. [Choosing a layout](choosing-a-layout.md)
2. [Single index](single-index.md), then [rollover](rollover/index.md) for indices that rotate behind aliases
3. [Data streams](data-streams.md), and the modes [TSDB](tsdb.md) and [LogsDB](logsdb.md)
4. [Streams](streams.md), [wired streams](wired-streams.md), [ECS and OTel endpoints](ecs-and-otel-endpoints.md) and [downstream Streams features](streams-downstream-features.md)
5. [ILM and data stream lifecycle](ilm-and-lifecycle.md): retention, for any of the above
6. [AI index](ai-index.md): an index layout that carries AI-enriched fields

Next in the path: [keep an index in sync](../concepts/index.md).
