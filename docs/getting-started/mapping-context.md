---
navigation_title: Mapping context
---

# Mapping context and how it drives a channel

The target-specific attributes -- `[Index<T>]`, `[DataStream<T>]`, and `[WiredStream<T>]` -- on your mapping context drive everything the channel does: what kind of Elasticsearch target to create, which templates to put in place, how to format bulk operations, and how to manage aliases. This page is the complete reference for how attribute parameters map to channel behavior.

## Simplest form

```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
public static partial class MyContext;
```

This targets an index named `products`. The source generator produces `MyContext.Product.Context` -- an `ElasticsearchTypeContext` containing mappings JSON, settings, and accessor delegates.

## Target-specific attributes

Each Elasticsearch target type has its own attribute with properties that make sense for that target:

```csharp
// Index -- mutable documents, upserts, aliases
[Index<Product>(Name = "products")]

// Index with templated name -- resolved at runtime
[Index<Product>(NameTemplate = "products-{env}")]

// Data stream -- append-only, automatic rollover
[DataStream<LogEntry>(Type = "logs", Dataset = "myapp")]

// Wired stream -- serverless managed, no local bootstrap
[WiredStream<LogEntry>(Type = "logs", Dataset = "myapp")]
```

### What each target resolves to

| | Index | DataStream | WiredStream |
|---|---|---|---|
| **Ingest** | index `IngestTarget` | data stream `IngestTarget` | wired stream `IngestTarget` |
| **Bulk operation** | `index` (upsert) | `create` (append) | `create` (append) |
| **Bootstrap** | Component + index templates | Component + data stream templates | No steps |
| **Alias** | Configured or none | None | None |

## Document attributes

Attributes on your document class refine what the channel does with the target:

| Attribute | Effect |
|-----------|-------------------|
| `[Id]` | Bulk headers include `_id` field, enabling upserts instead of blind inserts |
| `[Timestamp]` | Required for data streams. Used for date-based index naming when `DatePattern` is set |
| `[ContentHash]` | Enables hash-based updates -- a document whose content hash is unchanged is not rewritten |
| `[Keyword]` | Maps to `keyword` field type in the component template |
| `[Text]` | Maps to `text` field type in the component template |
| `[Dimension]` | Marks a TSDB dimension field (requires `DataStreamMode = DataStreamMode.Tsdb`) |

## Index parameters

`[Index<T>]` supports the following properties:

```csharp
[Index<Product>(
    Name = "products",                    // Fixed index name
    WriteAlias = "products-write",        // Write alias for zero-downtime rotation
    ReadAlias = "products-search",        // Search alias spanning all indices
    DatePattern = "yyyy.MM.dd.HHmmss",   // Time-stamped index names
    Shards = 3,
    Replicas = 2,
    RefreshInterval = "5s",
    Dynamic = false
)]
```

| Parameter | Default | Effect |
|-----------|---------|--------|
| `Name` | Type name lowercased | Fixed index name (mutually exclusive with `NameTemplate`) |
| `NameTemplate` | None | Runtime-parameterized index name (see [templated index names](templated-index-names.md)) |
| `WriteAlias` | None | Enables `LatestAndSearchAliasStrategy` |
| `ReadAlias` | None | Search alias spanning all matching indices |
| `DatePattern` | None | Creates time-stamped index names (e.g. `products-2026.02.15.120000`) and auto-derives search pattern |
| `Shards` | -1 (omitted) | Number of primary shards: `-1` leaves the setting out (Elasticsearch Serverless needs that), otherwise at least 1. Anything else is the error [`EMAP009`](../mapping/generator-diagnostics.md#emap009) |
| `Replicas` | -1 (omitted) | Number of replica shards: `-1` leaves the setting out, otherwise at least 0 (`EMAP009` for the rest) |
| `RefreshInterval` | None | Index refresh interval |
| `Dynamic` | `true` | When `false`, unmapped fields are silently ignored |
| `Configuration` | None | Static class with `ConfigureAnalysis`/`ConfigureMappings` methods |
| `Variant` | None | Registers multiple configurations for the same type |
| `MappingVersion` | None | Version stored in `_meta.mapping_version` of the templates, so an older deployment cannot overwrite a newer one. `MappingVersions.FromAssembly` takes the version of the assembly that contains the context. See [the version guard](../concepts/steps.md#the-solution-mappingversion) |
| `AiIndex` | `false` | Adds the AI index fields to the mapping. See [AI index](../index-management/ai-index.md) |

### Alias resolution

| WriteAlias | ReadAlias | Strategy |
|-----------|-----------|----------|
| Not set | Not set | `NoAliasStrategy` |
| Set | Set | `LatestAndSearchAliasStrategy` -- swaps write alias to latest index, search alias spans all |

### SearchPattern auto-derivation

`SearchPattern` is no longer a manual parameter. When `DatePattern` is set, the search pattern is auto-derived as `"{writeTarget}-*"`. When `DatePattern` is not set, no search pattern is generated.

## Templated index names

Use `NameTemplate` for index names that depend on runtime parameters:

```csharp
[Index<KnowledgeArticle>(
    NameTemplate = "docs-{searchType}-{env}",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
```

This generates `CreateContext(string searchType, string? env = null)` instead of a static `Context` property. The `{env}`, `{environment}`, and `{namespace}` placeholders are optional and resolve from environment variables when omitted.

See [templated index names](templated-index-names.md) for the full reference.

## Data stream parameters

`[DataStream<T>]` controls the data stream naming convention `{type}-{dataset}-{namespace}`:

```csharp
[DataStream<LogEntry>(
    Type = "logs",                        // Required: logs, metrics, traces, etc.
    Dataset = "myapp",                    // Required: source identifier
    Namespace = "production",             // Optional: defaults from environment variables
    DataStreamMode = DataStreamMode.Tsdb  // Optional: Default, LogsDb, or Tsdb
)]
```

| Parameter | Default | Effect |
|-----------|---------|--------|
| `Type` | Required | Data category (`logs`, `metrics`, `traces`) |
| `Dataset` | Required | Source identifier |
| `Namespace` | Environment variable | Environment (`production`, `staging`). Resolves from `DOTNET_ENVIRONMENT` > `ASPNETCORE_ENVIRONMENT` > `ENVIRONMENT` > `"dev"` when omitted |
| `DataStreamMode` | `Default` | `Default`, `LogsDb`, or `Tsdb` |
| `Configuration` | None | Static class with `ConfigureAnalysis`/`ConfigureMappings` methods |
| `Variant` | None | Registers multiple configurations for the same type |
| `MappingVersion` | None | Same as on `[Index<T>]`: the version guard for the templates |
| `AiIndex` | `false` | Same as on `[Index<T>]` |

Data stream name: `{type}-{dataset}-{namespace}` (e.g. `logs-myapp-production`)

## Wired stream parameters

`[WiredStream<T>]` is similar to `[DataStream<T>]` but bootstrap is fully managed by Elasticsearch. Documents are sent to a managed bulk endpoint:

```csharp
[WiredStream<LogEntry>(
    Type = "logs",
    Dataset = "myapp",
    IngestEndpoint = WiredStreamIngestEndpoint.LogsEcs
)]
```

| Parameter | Default | Effect |
|-----------|---------|--------|
| `Type` | Required | Data category (naming / search patterns) |
| `Dataset` | Required | Source identifier |
| `Namespace` | Environment variable | Resolved from environment when omitted |
| `IngestEndpoint` | `Logs` | Bulk path: `logs`, `logs.ecs`, or `logs.otel` |
| `Configuration` | None | Static class with configuration methods |
| `Variant` | None | Registers multiple configurations for the same type |

:::{note}
`[WiredStream<T>]` has no `MappingVersion` and no `AiIndex`. Both act on a template, and a wired stream has none: Elasticsearch manages it. Use `[DataStream<T>]` when you manage the template yourself.
:::

See [Wired streams](../index-management/wired-streams.md) and [ECS and OTel endpoints](../index-management/ecs-and-otel-endpoints.md).

## Variants

Use `Variant` to define multiple index configurations for the same document type:

```csharp
[ElasticsearchMappingContext]
[Index<Article>(
    Name = "articles-lexical",
    WriteAlias = "articles-lexical",
    ReadAlias = "articles-lexical-search",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
[Index<Article>(
    Name = "articles-semantic",
    Variant = "Semantic",
    WriteAlias = "articles-semantic",
    ReadAlias = "articles-semantic-search",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
public static partial class ArticleContext;
```

This generates:
- `ArticleContext.Article.Context` (lexical, default variant)
- `ArticleContext.ArticleSemantic.Context` (semantic variant)

Use variants with `IngestWorkflows.IncrementalSync` to coordinate multiple indices over the same data. See [semantic enrichment](../use-cases/semantic-enrichment.md) for an end-to-end example.

## Overriding what the channel infers

When what the channel infers from the context isn't enough, use the `IngestStrategy` and `BootstrapPlans` factory methods:

```csharp
// Add 30-day retention to a data stream
var strategy = IngestStrategy.DataStream<LogEntry>(context, "30d");
var options = new IngestChannelOptions<LogEntry>(transport, strategy, context);

// Add ILM to an index
var strategy = IngestStrategy.Index<Product>(context,
    BootstrapPlans.IndexWithIlm("products-policy"));
var options = new IngestChannelOptions<Product>(transport, strategy, context);
```

See [concepts](../concepts/index.md) for the complete factory method reference.
