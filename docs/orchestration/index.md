---
navigation_title: Orchestration
---

# Orchestration

Workflows coordinate multiple channels for complex ingestion runs. When you need to manage multiple indices, handle schema migrations, or synchronize alias swaps across channels, an `IngestWorkflows` preset handles the coordination so you don't have to write that logic yourself. Channels that only need to bootstrap and write independently need no workflow: each `IngestChannel<T>` bootstraps itself (see [steps](../concepts/steps.md)). To add your own work to a workflow, see [workflow steps](steps.md).

## IngestWorkflows.IncrementalSync

`IngestWorkflows.IncrementalSync` coordinates a primary and secondary channel for incremental sync workflows. It decides whether to fill the secondary by reindex (it exists and its schema did not change) or by multiplexing (it is new or its schema changed), and handles drain, refresh, alias swapping, and cleanup in a single `CompleteAsync` call. Every run sends the whole data set: what it does not send is removed.

Internally, the workflow uses [helper APIs](../helpers/index.md) (`ServerReindex`, `DeleteByQuery`) for its reindex and cleanup operations, with monitoring of the server-side tasks.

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

[Learn more ->](incremental-sync.md)

## IngestWorkflows.DeltaSync

`IngestWorkflows.DeltaSync` coordinates the same two indices for a source that sends only additions and updates. It never deletes, and when a mapping change creates a new index it backfills it from the old one before accepting writes.

```csharp
using var run = IngestWorkflows.DeltaSync<Product>(transport, primary, secondary);
await run.StartAsync(BootstrapMethod.Failure);
await foreach (var p in run.BackfillRolledOverIndicesAsync()) { }
run.TryWrite(changedProduct);
await run.CompleteAsync();
```

[Learn more ->](delta-sync.md)

## Lower-level helpers

Workflows use [helper APIs](../helpers/index.md) internally for `_reindex`, `_delete_by_query`, and PIT-based iteration. If you need direct control over a single operation without a workflow, use the helpers directly.
