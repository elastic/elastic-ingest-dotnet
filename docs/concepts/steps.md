---
navigation_title: Steps
---

# Steps

A bootstrap plan controls how Elasticsearch infrastructure (templates, policies, endpoints) is created before ingestion begins.

## Why

Your channel needs Elasticsearch infrastructure to exist before it can write data: component templates define your mappings and settings, index templates tie them together, and optional ILM policies or lifecycle configurations manage data retention. A bootstrap plan creates all of this automatically so you don't have to manage it manually.

## BootstrapPlans factory

The easiest way to create a bootstrap plan is through the `BootstrapPlans` factory:

```csharp
// Data stream (component + data stream templates)
BootstrapPlans.DataStream()

// Data stream with retention (a data stream lifecycle, serverless-compatible)
BootstrapPlans.DataStream("30d")

// Data stream with ILM
BootstrapPlans.DataStreamWithIlm("my-policy", hotMaxAge: "7d", deleteMinAge: "90d")

// Index (component + index templates)
BootstrapPlans.Index()

// Index with ILM
BootstrapPlans.IndexWithIlm("my-policy", hotMaxAge: "30d", deleteMinAge: "180d")

// No steps (wired streams)
BootstrapPlans.None()
```

Pass the result to an `IngestStrategy` factory method:

```csharp
var strategy = IngestStrategy.DataStream<LogEntry>(context,
    BootstrapPlans.DataStreamWithIlm("logs-policy", hotMaxAge: "7d", deleteMinAge: "90d"));
var options = new IngestChannelOptions<LogEntry>(transport, strategy, context);
```

## StepPlan

A bootstrap plan is a `StepPlan`: an ordered list of `IIngestStep` instances (namespace `Elastic.Ingest.Elasticsearch.Steps`). `StepPlan.Create` checks the plan when it is built: a step that needs a context key (for example the channel hash) must come after a step that provides it.

```csharp
var plan = StepPlan.Create(BootstrapKeys.Available,
[
    new ComponentTemplateStep(),
    new DataStreamTemplateStep()
]);
```

The plan runner runs the steps in order and stops at the first failure. The channel runs the plan for you when it bootstraps; bootstrap is async only (`BootstrapElasticsearchAsync`).

## Bootstrap steps

Each step performs a single bootstrap action:

| Step | Purpose |
|------|---------|
| `ComponentTemplateStep` | Creates settings and mappings component templates, and provides the channel hash |
| `IndexTemplateStep` | Creates an index template (without data stream) |
| `DataStreamTemplateStep` | Creates an index template with `"data_stream": {}`; takes the data retention in its constructor |
| `IndexMappingPatchStep` | Adds missing fields to the mapping of an existing index |
| `InferenceEndpointStep` | Creates ELSER inference endpoints |
| `IlmPolicyStep` | Creates an ILM policy (skipped on serverless) |

A wired stream needs no steps: `BootstrapPlans.None()` is an empty plan.

## Bootstrap methods

The `BootstrapMethod` enum controls error handling:

| Method | Behavior |
|--------|----------|
| `None` | Skip bootstrap entirely |
| `Silent` | Never throw: the bootstrap returns `false` on failure |
| `Failure` | Throw the failure once |

## Step ordering

Steps run in the order they're provided; what a step needs is declared as `Requires`. Common orderings:

::::{tab-set}
:group: ordering
:::{tab-item} Data stream with ILM
```csharp
StepPlan.Create(BootstrapKeys.Available,
[
    new IlmPolicyStep("my-policy", "30d", "90d"),
    new ComponentTemplateStep("my-policy"),
    new DataStreamTemplateStep()
]);
```
:::
:::{tab-item} Data stream with lifecycle (serverless-compatible)
```csharp
StepPlan.Create(BootstrapKeys.Available,
[
    new ComponentTemplateStep(),
    new DataStreamTemplateStep("30d")
]);
```
:::
:::{tab-item} Semantic index
```csharp
StepPlan.Create(BootstrapKeys.Available,
[
    new InferenceEndpointStep("my-elser"),
    new ComponentTemplateStep(),
    new IndexTemplateStep()
]);
```
:::
::::

## Custom steps

Derive from `BootstrapStep` and declare what the step reads and sets. The keys of `BootstrapKeys` are `Inputs` (what the channel tells the step about itself), `IsServerless`, `ChannelHash` and `MappingConflicts`.

```csharp
public class CustomPipelineStep : BootstrapStep
{
    public override string Name => "CustomPipeline";

    public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
    {
        var inputs = context.Get(BootstrapKeys.Inputs);
        var response = await context.Transport.RequestAsync<StringResponse>(
            HttpMethod.PUT, "_ingest/pipeline/my-pipeline", PostData.String("{}"), cancellationToken: ctx);

        return response.ApiCallDetails.HasSuccessfulStatusCode
            ? StepOutcome.Succeeded()
            : Fail($"Failure to create the pipeline for {inputs.TemplateWildcard}: {response}");
    }
}
```

## Hash-based short-circuit

`IndexTemplateStep` and `DataStreamTemplateStep` check if the existing template's `_meta.hash` matches the current channel hash. If it matches, the template PUT is skipped, avoiding unnecessary API calls.

## Version-aware bootstrap guards

By default, bootstrap uses **hash-only** comparison: if the template hash matches, skip; if it differs, re-bootstrap. This works well for single-version deployments, but can cause problems during rolling upgrades.

### The problem

Consider a pool of pods running behind a load balancer. You deploy version N, which upgrades the index template with new mappings. A pod still on version N-1 restarts, computes a different hash (its mappings are older), and re-bootstraps — **overwriting version N's templates** with version N-1's mappings.

### The solution: `MappingVersion`

Set `MappingVersion` on your index or data stream attribute. When configured, the version is stored in `_meta.mapping_version` on all templates. During bootstrap, if the remote template was deployed by a **newer** version, bootstrap is skipped — the older pod refuses to downgrade.

:::{note}
`MappingVersion` is **opt-in**. When omitted, behavior is unchanged — pure hash-based comparison.

This is separate from `_meta.assembly_version`, which always reflects the library version and is purely informational.
:::

### Usage

**Default — hash-only (no version guard):**

```csharp
[Index<Product>(Name = "products")]
```

No `MappingVersion` is set. Templates are updated whenever the hash changes, regardless of which version is deploying. This is the existing behavior.

**Explicit version (via attribute):**

```csharp
[Index<Product>(Name = "products", MappingVersion = "1.0.0")]

[DataStream<LogEntry>(Type = "logs", Dataset = "myapp", MappingVersion = "2.1.0")]
```

Set `MappingVersion` to a version string parseable by `System.Version` (e.g. `"1.0.0"`, `"2.3.1"`). Bump it when you release mapping changes.

**Application assembly version (via attribute):**

Use `MappingVersionFromAssembly` to automatically resolve the version from your application's assembly at runtime. The source generator emits code that reads `typeof(YourMappingContext).Assembly.GetName().Version` — so the version tracks your project's `<Version>` or `<AssemblyVersion>` MSBuild property:

```csharp
[Index<Product>(Name = "products", MappingVersionFromAssembly = true)]

[DataStream<LogEntry>(Type = "logs", Dataset = "myapp", MappingVersionFromAssembly = true)]
```

When both `MappingVersionFromAssembly` and `MappingVersion` are set, `MappingVersionFromAssembly` takes precedence.

**Programmatic usage:**

When not using attributes, set `MappingVersion` directly on `ElasticsearchTypeContext` or override a source-generated context:

```csharp
// Override a source-generated context with a runtime version
var appVersion = typeof(MyMappingContext).Assembly.GetName().Version?.ToString();
var context = MyMappingContext.Product.Context with { MappingVersion = appVersion };
var options = new IngestChannelOptions<Product>(transport, context);
```
