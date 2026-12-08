---
navigation_title: Catalog data
---

# Catalog data use case

This guide covers versioned reference data with dual-index orchestration -- for example, a knowledge base where you maintain both a lexical search index and a semantic search index.

## Why

Versioned snapshots of reference data need zero-downtime schema changes. When you maintain multiple search indices over the same data (for example, lexical and semantic), you need a way to coordinate writes, detect schema changes, and swap aliases atomically -- without manual orchestration code.

## Scenario

- Reference data is synced periodically from a source system
- Each document has a stable ID and a content hash for deduplication
- Two indices are maintained: one for lexical search, one for semantic search (different mappings)
- Index swaps should be atomic via aliases
- Unchanged schemas should reuse existing indices (no unnecessary reindexing)

## Single-channel pattern

Start with a single index before adding orchestration complexity:

```csharp
[ElasticsearchMappingContext]
[Index<KnowledgeArticle>(
    Name = "knowledge",
    WriteAlias = "knowledge",
    ReadAlias = "knowledge-search",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
public static partial class KnowledgeContext;

var options = new IngestChannelOptions<KnowledgeArticle>(transport, KnowledgeContext.KnowledgeArticle.Context);
using var channel = new IngestChannel<KnowledgeArticle>(options);

await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

foreach (var article in await GetArticlesFromSource())
    channel.TryWrite(article);

await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30), ctx);
await channel.ApplyAliasesAsync(string.Empty, ctx);
```

This gives you hash-based index reuse, alias swapping, and upserts -- all from the index declaration.

## Document type

```csharp
public class KnowledgeArticle
{
    [Id]
    [Keyword]
    public string Url { get; set; }

    [Text(Analyzer = "standard")]
    public string Title { get; set; }

    [Text(Analyzer = "standard")]
    public string Body { get; set; }

    [ContentHash]
    [Keyword]
    public string Hash { get; set; }

    [Timestamp]
    [JsonPropertyName("@timestamp")]
    public DateTimeOffset UpdatedAt { get; set; }
}
```

## Dual-index orchestration

When you need a second index with different mappings (for example, semantic search), use `IngestWorkflows.IncrementalSync` to coordinate both indices automatically.

### Mapping context with variants

Use the `Variant` parameter to define multiple index configurations for the same document type:

```csharp
[ElasticsearchMappingContext]
[Index<KnowledgeArticle>(
    Name = "knowledge-lexical",
    WriteAlias = "knowledge-lexical",
    ReadAlias = "knowledge-lexical-search",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
[Index<KnowledgeArticle>(
    Name = "knowledge-semantic",
    Variant = "Semantic",
    WriteAlias = "knowledge-semantic",
    ReadAlias = "knowledge-semantic-search",
    DatePattern = "yyyy.MM.dd.HHmmss"
)]
public static partial class ExampleMappingContext;
```

This generates two type contexts:
- `ExampleMappingContext.KnowledgeArticle.Context` (lexical)
- `ExampleMappingContext.KnowledgeArticleSemantic.Context` (semantic variant)

### IngestWorkflows.IncrementalSync

The workflow coordinates both indices, handling schema change detection and the decision between reindex and multiplex modes automatically:

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(new Uri("http://localhost:9200"))
);

using var run = IngestWorkflows.IncrementalSync<KnowledgeArticle>(
    transport,
    primary: ExampleMappingContext.KnowledgeArticle.Context,
    secondary: ExampleMappingContext.KnowledgeArticleSemantic.Context);

// Optional: add tasks that run before channel bootstrap
run.AddPreBootstrapTask(async (transport, ctx) =>
{
    // Create synonym sets, query rules, or other prerequisites
});

var context = await run.StartAsync(BootstrapMethod.Failure);
Console.WriteLine($"Mode: {context.Strategy}"); // Reindex or Multiplex

// Write documents -- the run routes to the right channels
foreach (var article in await GetArticlesFromSource())
    run.TryWrite(article);

// Drain, reindex/multiplex, alias swap, cleanup
var success = await run.CompleteAsync(drainMaxWait: TimeSpan.FromSeconds(30));
```

### Mode selection

The workflow selects the mode:

- **Reindex**: when the secondary alias exists and the secondary schema is unchanged (its template hash matches). Only the primary channel receives writes; the secondary is updated via `_reindex` after drain.
- **Multiplex**: when the secondary schema has changed or the secondary index doesn't exist yet. Both channels receive every document simultaneously.

See [incremental sync](../orchestration/incremental-sync.md) for detailed diagrams of both modes.

### Post-completion hook

Run custom logic after the completion finished:

```csharp
using var run = IngestWorkflows.IncrementalSync<KnowledgeArticle>(transport, primary, secondary, o =>
    o.OnPostComplete = async (context, transport, ct) =>
    {
        Console.WriteLine($"Mode used: {context.Strategy}");
        Console.WriteLine($"Batch timestamp: {context.BatchTimestamp}");
        // Trigger downstream processes, send notifications, etc.
    });
```

## What auto-configures

Because the index declarations include `WriteAlias`, `ReadAlias`, `DatePattern`, and `[ContentHash]`, the channels automatically use:

| Behavior | Resolved to |
|----------|----------|
| Ingest | index `IngestTarget` -- uses `[Id]` for upserts |
| Bootstrap | `BootstrapPlans.Index()`: component + index templates |
| Alias | `LatestAndSearchAliasStrategy` -- manages write and search aliases |

## Related

- [Incremental sync](../orchestration/incremental-sync.md): detailed orchestration workflow with mermaid diagrams
- [Alias and rollover](../concepts/alias-and-rollover.md): how alias swapping works
