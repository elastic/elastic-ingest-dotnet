---
navigation_title: Custom strategies
---

# Custom strategies

All strategy interfaces can be implemented to customize channel behavior. Before implementing a custom strategy from scratch, check whether you can achieve your goal by composing existing pieces with the factory methods.

## Composing with factory methods

The `IngestStrategies` and `BootstrapPlans` factories cover most use cases. You can extend them by passing a custom bootstrap plan that includes your own steps alongside the built-in ones:

```csharp
var bootstrap = StepPlan.Create(BootstrapKeys.Available,
[
    new CustomPipelineStep(),           // your custom step
    new ComponentTemplateStep(),        // built-in
    new DataStreamTemplateStep()        // built-in
]);
var strategy = IngestStrategies.DataStream<LogEntry>(context, bootstrap);
var options = new IngestChannelOptions<LogEntry>(transport, strategy, context);
```

This gives you the standard data stream ingest and alias strategies while inserting your custom bootstrap logic.

## Implementing a bootstrap step

Derive from `BootstrapStep` for any setup action. A step reports `StepOutcome.Succeeded()`, `Skipped(reason)` or `Failed(message, error)`. The `StepPlanRunner` throws the first failure with `BootstrapMethod.Failure` and never throws with `Silent`, so the step does not look at the method itself.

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

There is no interface to implement for the per-document bulk action. An `IngestTarget<T>` is data, created by `IngestTarget.ForIndex`, `ForDataStream` and `ForWiredStream`. The id, the content hash and the timestamp of a document come from `[Id]`, `[ContentHash]` and `[Timestamp]` on the document type, through the `ElasticsearchTypeContext`. See [ingest targets](../strategies/ingest.md).

## Key patterns

When implementing custom strategies:

1. **Steps are async only** - there is no sync twin to implement
2. **Use `ConfigureAwait(false)`** on all await calls
3. **Return `StepOutcome.Failed`** (or `Fail(...)` in a `BootstrapStep`) instead of throwing; the runner applies `BootstrapMethod`
4. **Use `StringResponse`** for transport calls that need response body inspection
5. **Use `VoidResponse`** for transport calls where you only check the status code
