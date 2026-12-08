---
navigation_title: Orchestration
---

# Orchestration

Workflows coordinate multiple channels for complex ingestion runs. When you need to manage multiple indices, handle schema migrations, or synchronize alias swaps across channels, an `IngestWorkflows` preset handles the coordination so you don't have to write that logic yourself. Channels that only need to bootstrap and write independently need no workflow: each `IngestChannel<T>` bootstraps itself (see [steps](../concepts/steps.md)). To add your own work to a workflow, see [workflow steps](steps.md).

## IngestWorkflows.IncrementalSync

`IngestWorkflows.IncrementalSync` coordinates a primary and secondary channel for incremental sync workflows. It automatically determines whether to use reindex mode (same schema) or multiplex mode (schema change), and handles drain, refresh, alias swapping, and cleanup in a single `CompleteAsync` call.

Internally, the workflow uses [helper APIs](../helpers/index.md) (`ServerReindex`, `DeleteByQuery`) for its reindex and cleanup operations, with proper async task monitoring via `ElasticsearchTaskMonitor`.

```csharp
using var run = IngestWorkflows.IncrementalSync<Product>(
    transport,
    primary: MyContext.Product.Context,
    secondary: MyContext.ProductSemantic.Context);

var strategy = await run.StartAsync(BootstrapMethod.Failure);
foreach (var product in products)
    run.TryWrite(product);
await run.CompleteAsync(drainMaxWait: TimeSpan.FromSeconds(30));
```

[Learn more ->](incremental-sync.md)

## Lower-level helpers

Workflows use [helper APIs](../helpers/index.md) internally for `_reindex`, `_delete_by_query`, and PIT-based iteration. If you need direct control over a single operation without a workflow, use the helpers directly.
