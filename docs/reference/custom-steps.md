---
navigation_title: Custom steps
---

# Custom steps

A channel is composed from a target, a bootstrap plan of steps, an alias service and a rollover service. Most customization is a step in the plan. Before you write one, check whether composing the existing pieces with the factory methods does the job.

## Composing with factory methods

The `IngestStrategy` and `BootstrapPlans` factories cover most use cases. You can extend them by passing a custom bootstrap plan that includes your own steps alongside the built-in ones:

```csharp
var bootstrap = StepPlan.Create(BootstrapKeys.Available,
[
    new CustomPipelineStep(),           // your custom step
    new ComponentTemplateStep(),        // built-in
    new DataStreamTemplateStep()        // built-in
]);
var strategy = IngestStrategy.DataStream<LogEntry>(context, bootstrap);
var options = new IngestChannelOptions<LogEntry>(transport, strategy, context);
```

This gives you the standard data stream ingest and alias strategies while inserting your custom bootstrap logic.

## Implementing a bootstrap step

Derive from `BootstrapStep` for any setup action. A step reports `StepOutcome.Succeeded()`, `Skipped(reason)` or `Failed(message, error)`. The plan runner throws the first failure with `BootstrapMethod.Failure` and never throws with `Silent`, so the step does not look at the method itself.

```csharp
public class CustomPipelineStep : BootstrapStep
{
    public override string Name => "CustomPipeline";

    public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
    {
        var body = """{ "description": "My pipeline", "processors": [] }""";
        var response = await context.Transport.RequestAsync<StringResponse>(
            HttpMethod.PUT, "_ingest/pipeline/my-pipeline",
            PostData.String(body), cancellationToken: ctx
        ).ConfigureAwait(false);

        return response.ApiCallDetails.HasSuccessfulStatusCode
            ? StepOutcome.Succeeded()
            : Fail($"Failed to create pipeline: {response}", response.ApiCallDetails.OriginalException);
    }
}
```

## Where documents go

There is no interface to implement for the per-document bulk action. An `IngestTarget<T>` is data, created by `IngestTarget.Index`, `IngestTarget.DataStream` and `IngestTarget.WiredStream`. The id, the content hash and the timestamp of a document come from `[Id]`, `[ContentHash]` and `[Timestamp]` on the document type, through the `ElasticsearchTypeContext`. See [ingest targets](../concepts/targets.md).

## Key patterns

When you write a custom step:

1. **Steps are async only** - there is no sync twin to implement
2. **Use `ConfigureAwait(false)`** on all await calls
3. **Return `StepOutcome.Failed`** (or `Fail(...)` in a `BootstrapStep`) instead of throwing; the runner applies `BootstrapMethod`
4. **Use `StringResponse`** for transport calls that need response body inspection
5. **Use `VoidResponse`** for transport calls where you only check the status code

## Steps in a workflow

A step can also join a [workflow](../orchestration/steps.md): put it in `PreBootstrapSteps`, `PrepareSteps` or `CompleteSteps` of the options. A step that changes the cluster (`MutatesCluster`, the default of `BootstrapStep`) is recorded when it finishes, and is not repeated when an interrupted completion is resumed.

## Alias and rollover

The alias service (`IAliasStrategy`) and the rollover service (`IRolloverStrategy`) are interfaces you can implement and pass to the `IngestStrategy<T>` constructor. See [alias and rollover](../concepts/alias-and-rollover.md).
