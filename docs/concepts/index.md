---
navigation_title: Concepts
---

# Concepts

Three concepts describe what the library does. Each page says what the concept is, what it holds and where to read more.

| Concept | Is | Page |
|---|---|---|
| Target | Immutable data that says where documents go: the bulk URL, the operation header of each document, the refresh targets. It makes no network call. | [Targets](targets.md) |
| Step | One unit of Elasticsearch-side work (a template, a policy, an endpoint, a drain, a reindex). A step declares what it needs and what it provides. An ordered, checked list of steps is a `StepPlan`. | [Steps](steps.md) |
| Workflow | A set of channels with a start plan and a completion plan, run as one unit: `IngestWorkflows.IncrementalSync` and `IngestWorkflows.DeltaSync`. | [Workflows](workflows.md) |

The zero-config path (`new IngestChannelOptions<T>(transport, typeContext)`) picks all three from the entity target of the mapping context:

| Entity target | Target | Bootstrap steps | Alias |
|---------------|--------|-----------|-------|
| DataStream | data stream `IngestTarget` | Component + DataStream templates | No alias |
| Index | index `IngestTarget` | Component + Index templates | Latest + search (if configured) |
| WiredStream | wired stream `IngestTarget` | No steps | No alias |

## Factory methods

`IngestStrategy` composes a target, a bootstrap plan and the alias and rollover services for a type context. `BootstrapPlans` creates the plans:

```csharp
// Auto-detect from type context (zero-config)
var composed = IngestStrategy.Context<MyDoc>(context);

// Data stream with retention
var composed = IngestStrategy.DataStream<LogEntry>(context, "30d");

// Data stream with an ILM policy
var composed = IngestStrategy.DataStream<LogEntry>(context,
    BootstrapPlans.DataStreamWithIlm("my-policy", hotMaxAge: "7d", deleteMinAge: "90d"));

// Index with an ILM policy
var composed = IngestStrategy.Index<Product>(context, BootstrapPlans.IndexWithIlm("my-policy"));

// Wired stream (no steps)
var composed = IngestStrategy.WiredStream<LogEntry>(context);
```

The plans are `DataStream()`, `DataStream("30d")`, `DataStreamWithIlm(...)`, `Index()`, `IndexWithIlm(...)` and `None()`.

See also [alias and rollover](alias-and-rollover.md) and [custom implementations](../reference/custom-steps.md).

## Read in this order

This section is about keeping an index in sync with a source, and it builds from the parts to the whole:

1. [Targets](targets.md), [steps](steps.md) and [workflows](workflows.md): the three concepts above
2. [Alias and rollover](alias-and-rollover.md): how an index is swapped for a new one without downtime
3. [Orchestration](../orchestration/index.md): the two workflows, [incremental sync](../orchestration/incremental-sync.md) and [delta sync](../orchestration/delta-sync.md), and [steps in a workflow](../orchestration/steps.md)
4. [Helpers](../helpers/index.md): the reindex, delete-by-query and point-in-time operations the workflows are built on, which you can also call yourself

Next in the path: [enrich with AI](../ai-enrichment.md), or jump to the [recipes](../use-cases/index.md).
