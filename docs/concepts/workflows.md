---
navigation_title: Workflows
---

# Workflows

A workflow runs several channels as one unit: it starts them, routes the writes, and completes them in a fixed order (drain, refresh, alias swap, cleanup). The presets are created by `IngestWorkflows`:

```csharp
using var run = IngestWorkflows.IncrementalSync<Product>(
    transport,
    primary: MyContext.Product.Context,
    secondary: MyContext.ProductSemantic.Context,
    o => o.ForceReindex = false);

await run.StartAsync(BootstrapMethod.Failure);
foreach (var product in products)
    run.TryWrite(product);
await run.CompleteAsync();
```

The run is an `IIngestRun<T>`. `IngestWorkflows.DeltaSync` returns an `IDeltaIngestRun<T>`.

## What a run goes through

The lifecycle of a run is a state machine with a specification: `NotStarted`, `Starting`, `Started`, `Completing`, `Completed`, `Interrupted` and `Disposed`. A completion that fails after its first cluster change ends `Interrupted`: writes are refused, and the next `CompleteAsync` resumes at the first step that did not finish. See [state machines](../architecture/state-machines.md) for the diagrams, generated from the specifications.

## Adding your own steps

The options of a workflow take steps that join its plans (`PreBootstrapSteps`, `PrepareSteps`, `CompleteSteps`). The plans are checked when the workflow is built, so a step that needs a key nobody provides fails at once. See [orchestration steps](../orchestration/steps.md).

## Reading on

- [Incremental sync](../orchestration/incremental-sync.md)
- [Orchestration](../orchestration/index.md)
