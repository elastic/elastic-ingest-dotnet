---
navigation_title: Steps
---

# Steps in a workflow

`IngestWorkflows.IncrementalSync` and `DeltaSync` do their work in a fixed order. You add your own work to it with steps: an `IIngestStep` has a name, says which values of the [`IngestContext`](../strategies/bootstrap.md) it needs, and returns an outcome. Three lists on the options take them:

| List | Runs | Can read |
|---|---|---|
| `PreBootstrapSteps` | before the channels are bootstrapped | nothing: nothing is resolved yet |
| `PrepareSteps` | when the start finished, before `StartAsync` returns | `WorkflowKeys` |
| `CompleteSteps` | after the built-in completion (drain, alias swaps, reindex, cleanup), in order | `WorkflowKeys` |

```csharp
using var run = IngestWorkflows.DeltaSync<Product>(transport, primary, secondary, o =>
{
    o.PrepareSteps.Add(IngestSteps.BackfillRolledOver(p => Console.WriteLine($"{p.Label}: {p.Processed}/{p.Total}")));
    o.CompleteSteps.Add(IngestSteps.AiEnrich(enrichment, new AiEnrichmentOptions { MaxEnrichmentsPerRun = 500 }));
});
await run.StartAsync(BootstrapMethod.Failure);
```

## What a step can read

`WorkflowKeys` has `Strategy`, `BatchTimestamp`, `PrimaryWriteAlias`, `SecondaryWriteAlias`, `PrimaryReadAlias` and `SecondaryReadAlias`, and for the delta workflow `RolloverBackfills`. A step lists what it needs in `Requires`. The plans are checked when you build the workflow, so a step that needs something nothing provides, or two steps with the same name, throw `ArgumentException` before any request is made.

## Steps that ship

| Step | Where | What it does |
|---|---|---|
| `IngestSteps.BackfillRolledOver(onProgress)` | prepare, delta only | fills the indices a run rolled over from the ones they replace, and moves their write alias, so documents are accepted after `StartAsync` |
| `IngestSteps.AiEnrichmentInitialize(enrichment)` | pre-bootstrap | creates the lookup index, the enrich policy and its pipeline |
| `IngestSteps.AiEnrich(enrichment, options, onProgress)` | complete | enriches the secondary through its read alias, after the aliases swapped. A document that fails is reported and left for the next run |

The caller owns the `AiEnrichmentOrchestrator` and disposes it.

## Failure and resume

A step that fails throws, as a bootstrap with `BootstrapMethod.Failure` does. A complete step that says it `MutatesCluster` is recorded when it finishes: if the completion fails after that, `CompleteAsync` can be called again, and it continues at the first step that did not finish, because the steps that did are never repeated. The [state machines](../architecture/state-machines.md) page has the diagram.
