---
navigation_title: Delta sync
---

# IngestWorkflows.DeltaSync

`IngestWorkflows.DeltaSync` keeps a **primary** and a **secondary** index up to date from a source that sends only additions and updates, never a full snapshot. It uses the same pair of indices and the same alias swaps as [incremental sync](incremental-sync.md), with one difference that matters: **it never deletes.** A document that a run does not send is not gone, it just did not change.

| | Incremental sync | Delta sync |
|---|---|---|
| The source sends | Every document, every run | Only what changed |
| A document the run did not send | Removed from both indices | Stays |
| Cleanup after the run | `_delete_by_query` on the batch date | None |
| When the mapping changes | A new index is filled by the run | The run backfills the new index from the old one first |
| Returns | `IIngestRun<T>` | `IDeltaIngestRun<T>` |

```csharp
using var run = IngestWorkflows.DeltaSync<Product>(
    transport,
    primary: MyContext.Product.Context,
    secondary: MyContext.ProductSemantic.Context);

await run.StartAsync(BootstrapMethod.Failure);

// If the mapping changed, copy the history into the new index before accepting changes.
await foreach (var p in run.BackfillRolledOverIndicesAsync())
    Console.WriteLine($"{p.Label}: {p.Processed}/{p.Total}");

foreach (var changed in changedProducts)
    run.TryWrite(changed);

await run.CompleteAsync(drainMaxWait: TimeSpan.FromSeconds(30));
```

The primary document type needs `[BatchIndexDate]` and `[LastUpdated]` properties, both of them. The workflow throws `ArgumentException` when you create it without: the reindex of updates into the secondary compares `[LastUpdated]` to a cutoff.

## What a run does

`StartAsync` bootstraps the channels and picks a `SyncMode` the same way incremental sync does: reindex when the secondary exists and its template did not change, otherwise multiplex.

`CompleteAsync` then runs the completion plan, which has no delete steps:

| Mode | Steps of the completion |
|------|-------------------------|
| Reindex | refresh the primary, swap its aliases, make sure the secondary index exists, `_reindex` the documents updated in this run into the secondary, swap the primary again, swap the secondary's aliases, refresh both |
| Multiplex | refresh the primary, swap its aliases, refresh the secondary, swap its aliases (both channels received every document) |

## When the mapping changes

A delta run cannot rebuild an index from scratch, because the source does not send everything. So when a change of the mapping makes the workflow create a new index, `StartAsync` finds that the new index is empty while the write alias still points at the old one too, and records a **pending backfill** for each side (primary, secondary).

Until every backfill is done, writes are refused: `TryWrite` and `WaitToWriteAsync` throw `InvalidOperationException` saying how many rolled-over indices need a backfill. To clear them, enumerate `BackfillRolledOverIndicesAsync()`:

- It reindexes each old index into its new one with a server-side `_reindex`, and yields a `RolloverBackfillProgress` on every poll (`Label`, `SourceIndex`, `DestinationIndex`, `Total`, `Processed`, `Failed`, `Completed`).
- When a backfill finishes, it moves the write alias to the new index.
- It is safe to call every time: when nothing rolled over it yields nothing.
- It can be cancelled and resumed. A cancelled backfill stays pending, and the next `StartAsync` finds it again because the alias has not moved. `_reindex` into the same destination is idempotent for unchanged documents.

`StartAsync` returns a `DeltaOrchestratorContext<T>`. Its `PendingRolloverBackfills` lists what is waiting, so you can skip the call when it is empty, or show the user what is about to happen.

The same step is available as `IngestSteps.BackfillRolledOver(onProgress)` in `PrepareSteps`, which runs it as part of `StartAsync` so the call above is not needed. See [steps in a workflow](steps.md).

```csharp
using var run = IngestWorkflows.DeltaSync<Product>(transport, primary, secondary, o =>
    o.PrepareSteps.Add(IngestSteps.BackfillRolledOver(p => Console.WriteLine($"{p.Label}: {p.Processed}/{p.Total}"))));

await run.StartAsync(BootstrapMethod.Failure);   // backfilled when it returns
```

## Options

`DeltaSync` takes the same callback of options as incremental sync, without `ForceReindex` and `OnDeleteByQueryProgress` (nothing is deleted): `LastUpdatedField`, `BatchIndexDateField`, `BatchTimestamp`, `Provenance`, `ConfigurePrimary`, `ConfigureSecondary`, the three step lists, `OnReindexProgress`, `OnRolloverDecision` and `OnPostComplete`. The progress label of a backfill is `rollover-backfill-primary` or `rollover-backfill-secondary`. See the [options of incremental sync](incremental-sync.md#options).

## Choosing between them

- The source can tell you **everything that exists now**: use incremental sync. Deletions come for free.
- The source can only tell you **what changed since last time**: use delta sync, and delete documents yourself, for example with [delete by query](../helpers/delete-by-query.md).

## Next

[Steps in a workflow](steps.md) shows how to add your own work to either workflow, and [helpers](../helpers/index.md) covers the reindex and delete operations they are built on.
