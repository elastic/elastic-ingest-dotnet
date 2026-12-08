---
navigation_title: Testing
---

# Testing your ingest code

Code that writes to a channel is asynchronous, retries on a timer and talks to a cluster. You can still test it without a cluster and without sleeping, because the two things that make it hard are replaceable: the **transport** and the **clock**.

## Replace the transport

An `IngestChannel` or a `BulkSender` takes an `ITransport`. `Elastic.Transport` ships an `InMemoryRequestInvoker` that answers every request with a fixed body, so a `DistributedTransport` built on it never touches the network:

```csharp
var body = Encoding.UTF8.GetBytes("""{"errors":false,"items":[{"index":{"status":201}}]}""");
var transport = new DistributedTransport(
    new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")),
        new InMemoryRequestInvoker(body)));
```

The body decides how the channel sees the cluster: an item with `"status":201` succeeded, `"status":429` is retried, `"status":400` is rejected. To check what was sent, implement `IRequestInvoker` and record the requests, as the tests of this repository do. Its `ScriptedTransport` (in `tests/Elastic.Ingest.Elasticsearch.Tests/Bulk/ScriptedTransport.cs`) answers each request from a script, for example "the first call gets a 503 for the single item, the second a 201", and keeps every request body for assertions. It is a test helper in that project and is not part of the package: copy what you need.

A channel bootstraps itself before its first export, so a fake that only answers `_bulk` makes the channel fail its first export. Either make the fake answer the template requests as well, or set `BootstrapMethod = BootstrapMethod.None` on the options of a test that is about the bulk path and not the bootstrap.

## Replace the clock

Everything a channel does with time goes through `BufferOptions.TimeProvider`: how long a buffer has waited, the timer that flushes a partial buffer, the backoff between retries and the waits of `WaitToWriteAsync` and `WaitForDrainAsync`. It defaults to the system clock. Give it a `FakeTimeProvider` (the package `Microsoft.Extensions.TimeProvider.Testing`) and time moves only when the test says so, so a one-hour backoff costs nothing:

```csharp
var time = new FakeTimeProvider();
var sender = new BulkSender<Doc, Doc>(new BulkSenderOptions<Doc, Doc>
{
    Transport = scripted.Transport,                    // first answer 503 for the item, then 201
    BodyTypeInfo = TestContext.Default.Doc,
    Action = static d => BulkAction.Index(d.Id),
    Body = static d => d,
    Retry = BulkRetryPolicy.Default with { Backoff = static _ => TimeSpan.FromSeconds(1) },
    TimeProvider = time
});

var send = sender.SendAsync([new Doc("a")]);
while (!send.IsCompleted)
{
    time.Advance(TimeSpan.FromSeconds(1));              // the retry wakes up when the clock passes its backoff
    await Task.Yield();
}
var response = await send;
```

The same works for a channel: set `BufferOptions.TimeProvider`, write, advance the clock past `OutboundBufferMaxLifetime` to flush a partial batch, or past the backoff to see a retry. Do not put `Task.Delay` or `DateTime.UtcNow` in code that a test covers: they run on the wall clock and make the test slow or flaky. The workflows use the clock of the primary channel's options too, so polling a reindex task is deterministic.

Pin the timestamp of a workflow run with the option `BatchTimestamp` when a test compares documents or index names.

## Test a whole workflow against a model of the cluster

A workflow talks to the cluster dozens of times: templates, aliases, `_reindex`, `_delete_by_query`, refreshes. Scripting each answer is brittle. The repository tests the workflows against `ModelCluster` (`tests/Elastic.Ingest.Elasticsearch.Tests/Cluster/ModelCluster.cs`), a stateful in-memory model of the parts of Elasticsearch they use: templates with their `_meta`, indices created by the first write, mappings, aliases that move atomically, documents with the scripted hash upsert, reindex and delete-by-query as tasks that finish after a number of polls, and serverless detection.

It is useful in two ways you can copy:

- **Scenarios:** run a workflow several times against it with documents drawn from a small pool, changing the schema or the `mapping_version` between runs, and assert on the documents each alias resolves to. A reference model of what the indices should hold makes this a property test.
- **Fault injection:** fail the *k*-th request (a 500, a 429, a throw, or a task that finishes with failures) and check that a fault never ends as a completed run with diverged content. Sweeping *k* over every request of a scenario finds the step that mishandles a failure.

The model refuses a request it does not know with `NotSupportedException`, so a test fails loudly instead of passing on a guess, and it is checked against a real cluster by `ClusterParityTests` in the integration project.

## Test the state machines

The lifecycle of a channel, of a workflow run, of the bootstrap gate and of the task monitors are small state machines with a specification in the tests (`*SpecTests.cs`, written with CsCheck). The specifications generate the diagrams on the [state machines](../architecture/state-machines.md) page, and a test fails when the page and the specification differ. When you build your own channel on `Elastic.Channels`, the same approach works: write down the states, the transitions and the rules that must always hold, then check the implementation against them with random operation sequences.

## Integration tests against a real cluster

Some behaviour only a cluster can answer: how a mapping is applied, what an analyzer does, whether an alias swap is atomic. The repository's integration tests (`tests/Elastic.Ingest.Elasticsearch.IntegrationTests`) start an ephemeral cluster in CI and run the same scenarios as the model. Run your own against a cluster you can throw away, never against a shared or production one: bootstrap creates templates and the workflows delete documents and rotate indices.

## Next

[How it works](../architecture/index.md) explains the design that these tests check.
