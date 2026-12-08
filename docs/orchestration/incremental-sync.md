---
navigation_title: Incremental sync
---

# IngestWorkflows.IncrementalSync

`IngestWorkflows.IncrementalSync` keeps a **primary** and a **secondary** index in step with a source that sends the whole data set on every run. It handles mode selection, write routing, alias swapping, reindexing and cleanup. What a run does not send again is removed from both indices when it completes. If your source sends only what changed, use [delta sync](delta-sync.md).

```csharp
using var run = IngestWorkflows.IncrementalSync<Product>(
    transport,
    primary: MyContext.Product.Context,
    secondary: MyContext.ProductSemantic.Context);

await run.StartAsync(BootstrapMethod.Failure);
foreach (var product in products)
    run.TryWrite(product);
await run.CompleteAsync(drainMaxWait: TimeSpan.FromSeconds(30));
```

## The mode of a run

When `StartAsync` runs, the workflow bootstraps both channels and decides how the secondary is filled:

```mermaid
flowchart TD
    Start[StartAsync] --> PreBoot[Run pre-bootstrap steps and tasks]
    PreBoot --> BootP[Bootstrap primary channel]
    BootP --> Exists{Secondary write<br/>alias exists?}
    Exists -->|No| MX[Multiplex mode]
    Exists -->|Yes| BootS[Bootstrap secondary channel]
    BootS --> Hash{Secondary template<br/>changed?}
    Hash -->|Yes| MX
    Hash -->|No| RX[Reindex mode]
```

The rule is one line: **reindex when the secondary exists and its template did not change, otherwise multiplex.** Whether the primary changed does not matter, because the secondary is filled from what the primary received.

- **Reindex mode**: the secondary is still good. Only the primary receives writes, and the secondary is updated with `_reindex` after the drain.
- **Multiplex mode**: the secondary is new or its schema changed. Both channels receive every document.

`run.Strategy` (a `SyncMode`) tells you which one a run took, and the `IIngestRunContext` that `StartAsync` returns carries it too.

## Reindex mode

```mermaid
sequenceDiagram
    participant App
    participant Run as Workflow
    participant P as Primary Channel
    participant S as Secondary Channel
    participant ES as Elasticsearch

    App->>Run: StartAsync()
    Run->>P: Create + Bootstrap
    Run->>ES: HEAD secondary alias (exists)
    Run->>S: Create + Bootstrap (template unchanged)
    Run-->>App: SyncMode.Reindex

    loop Documents
        App->>Run: TryWrite(doc)
        Run->>P: TryWrite(doc)
        Note right of Run: Only the primary receives writes
    end

    App->>Run: CompleteAsync()
    Run->>P: Drain, refresh, swap primary aliases
    Run->>ES: _reindex updates (last_updated after the cutoff) into the secondary
    Run->>ES: _reindex with delete script, or _delete_by_query (what the run did not send)
    Run->>ES: _delete_by_query (cleanup of the primary)
    Run->>P: Swap primary aliases
    Run->>S: Swap secondary aliases, refresh both
    Run-->>App: true
```

1. Only the primary channel receives writes (less work for the cluster).
2. After the drain, the documents changed in this run are reindexed from the primary to the secondary.
3. What this run did not send is removed from the secondary, and then from the primary.
4. Both indices get their aliases swapped and are refreshed.

## Multiplex mode

```mermaid
sequenceDiagram
    participant App
    participant Run as Workflow
    participant P as Primary Channel
    participant S as Secondary Channel
    participant ES as Elasticsearch

    App->>Run: StartAsync()
    Run->>P: Bootstrap
    Run->>S: Bootstrap (new, or its template changed)
    Run-->>App: SyncMode.Multiplex

    loop Documents
        App->>Run: TryWrite(doc)
        Run->>P: TryWrite(doc)
        Run->>S: TryWrite(doc)
        Note right of Run: Both channels receive every document
    end

    App->>Run: CompleteAsync()
    Run->>P: Drain, refresh, swap aliases
    Run->>S: Drain, refresh, swap aliases
    Run->>ES: _delete_by_query (what the run did not send, from the primary)
    Run-->>App: true
```

1. Both channels receive every document, which handles the schema difference.
2. After the drain, both are refreshed and their aliases swapped.
3. What the run did not send is removed from the primary.

## Options

The second overload takes a callback that sets the options of the workflow:

```csharp
using var run = IngestWorkflows.IncrementalSync<Product>(transport, primary, secondary, o =>
{
    o.ForceReindex = false;
    o.ConfigurePrimary = opts => opts.BufferOptions.OutboundBufferMaxSize = 5_000;
    o.OnReindexProgress = (label, p) => Console.WriteLine($"{label}: {p.Created + p.Updated}/{p.Total}");
    o.OnDeleteByQueryProgress = (label, p) => Console.WriteLine($"{label}: {p.Deleted}");
    o.OnPostComplete = async (context, transport, ct) =>
        Console.WriteLine($"Mode: {context.Strategy}, batch: {context.BatchTimestamp}");
});
```

| Option | Default | What it does |
|--------|---------|--------------|
| `ForceReindex` | `false` | Replaces every incoming document even when its content hash matches the stored one. The next run without it skips unchanged documents again |
| `LastUpdatedField` | from `[LastUpdated]`, else `last_updated` | The field the reindex of updates compares to the batch timestamp |
| `BatchIndexDateField` | from `[BatchIndexDate]`, else `batch_index_date` | The field stamped on each document and used to remove what a run did not send |
| `BatchTimestamp` | the time the workflow was created | Pins the timestamp of the run, which also names a rolled-over index. Pin it to make a test deterministic |
| `Provenance` | `null` | Who wrote the documents, stamped on documents that derive from `AiIndexDocument` |
| `ConfigurePrimary`, `ConfigureSecondary` | `null` | Change the `IngestChannelOptions` of a channel before it is created |
| `PreBootstrapSteps`, `PrepareSteps`, `CompleteSteps` | empty | Your own work in the run: see [steps in a workflow](steps.md) |
| `OnReindexProgress`, `OnDeleteByQueryProgress` | `null` | Progress of each reindex or delete-by-query, with a label for the step |
| `OnRolloverDecision` | `null` | Called once for the primary and once for the secondary with what was decided about their index |
| `OnPostComplete` | `null` | Runs after the completion finished all its operations |

Give the primary document type `[BatchIndexDate]` and `[LastUpdated]` properties. The run stamps both with the batch timestamp, and the removal of what a run did not send and the reindex of updates query them. A document type without them has nothing to compare, so the cleanup cannot tell old documents from new ones.

## The run

| Member | What it does |
|--------|--------------|
| `AddPreBootstrapTask(Func<ITransport, CancellationToken, Task>)` | Adds a task that runs before the channels are bootstrapped, such as creating a synonym set. Returns the run for chaining |
| `StartAsync(BootstrapMethod, CancellationToken)` | Bootstraps the channels and decides the mode |
| `TryWrite`, `WaitToWriteAsync`, `TryWriteMany`, `WaitToWriteManyAsync` | Write to the primary, and to the secondary in multiplex mode |
| `CompleteAsync(TimeSpan?, CancellationToken)` | Drains, reindexes or multiplexes, swaps aliases and cleans up. Returns `false` and changes nothing when a channel did not drain in time |
| `Strategy` | The `SyncMode` the run took, after `StartAsync` |
| `BatchTimestamp` | The timestamp stamped on every document of the run |
| `Dispose()` | Disposes both channels |

A completion that fails after its first change to the cluster leaves the run `Interrupted`: writes are refused, and the next `CompleteAsync` resumes at the first step that did not finish. See [failure handling](../channels/failure-handling.md#what-a-workflows-completeasync-returns).

## Complete example

This example mirrors `examples/Elastic.Ingest.MultiChannel/`:

```csharp
// Document type
public class KnowledgeArticle
{
    [Id] [Keyword]
    public string Url { get; set; }

    [Text(Analyzer = "standard")]
    public string Title { get; set; }

    [Text(Analyzer = "standard")]
    public string Body { get; set; }

    [ContentHash] [Keyword]
    public string Hash { get; set; }

    [Timestamp] [JsonPropertyName("@timestamp")]
    public DateTimeOffset UpdatedAt { get; set; }

    [BatchIndexDate]
    public DateTimeOffset BatchIndexDate { get; set; }

    [LastUpdated]
    public DateTimeOffset LastUpdated { get; set; }
}

// Mapping context with two variants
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

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(new Uri("http://localhost:9200"))
);

using var run = IngestWorkflows.IncrementalSync<KnowledgeArticle>(
    transport,
    primary: ExampleMappingContext.KnowledgeArticle.Context,
    secondary: ExampleMappingContext.KnowledgeArticleSemantic.Context,
    o => o.ConfigurePrimary = opts => opts.BufferOptions.OutboundBufferMaxSize = 5_000);

// Optional: a task that runs before the channels are bootstrapped
run.AddPreBootstrapTask(async (t, ctx) =>
{
    // Create synonym sets, query rules, etc.
});

// Start: bootstrap and decide the mode
var context = await run.StartAsync(BootstrapMethod.Failure);
Console.WriteLine($"Using mode: {context.Strategy}");

// Write documents
foreach (var article in await GetArticles())
    run.TryWrite(article);

// Complete: drain, reindex or multiplex, alias swap, cleanup
var success = await run.CompleteAsync(drainMaxWait: TimeSpan.FromSeconds(30));
Console.WriteLine($"Completed: {success}");
```

## Loading a finite source

When the documents are a bounded sequence, one call does the whole run: start, write every document (waiting for room, so the source is read no faster than the channels take it), then complete.

```csharp
var result = await run.IngestAllAsync(GetArticles(), BootstrapMethod.Failure, drainMaxWait: TimeSpan.FromSeconds(30));
Console.WriteLine($"Read {result.Read}, completed: {result.Completed}");
```

It works on every run (`IEnumerable<T>` and `IAsyncEnumerable<T>`). The run must be new: the call starts it. `Completed` is what `CompleteAsync` returned, so `false` means a channel did not drain in time and nothing changed. When the source throws, the token is cancelled or the run stops accepting documents while reading, nothing is completed: the aliases stay where they were and the run is left for you to dispose (you can still call `CompleteAsync` yourself). The documents are pushed through the run's channels on purpose, so the drain and the alias swap run once and both indices get every document.

## Related

- [Catalog data](../use-cases/catalog-data.md): use case guide for catalog data with orchestration
- [Delta sync](delta-sync.md): the same two indices for a source that sends only changes
- [Alias and rollover](../concepts/alias-and-rollover.md): alias swapping behavior
