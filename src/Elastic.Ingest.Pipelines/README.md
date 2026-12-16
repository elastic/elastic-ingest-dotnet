# Elastic.Ingest.Pipelines

A host for many pipelines on [Elastic.Channels](https://www.nuget.org/packages/Elastic.Channels), in the shape of Beats: each pipeline is `in -> processor -> out`, and the host shares the limits between pipelines by priority class, so that a flood of debug logs cannot starve the audit trail.

**Preview, not packed yet.** The design is in [`docs/architecture/pipeline-host.md`](https://github.com/elastic/elastic-ingest-dotnet/blob/main/docs/architecture/pipeline-host.md), and a runnable program is in `examples/Elastic.Ingest.Pipelines.Example`.

## When to use it

Use it when one process ships several streams of events (logs, metrics, traces, audit) to one or more destinations and the streams should not hurt each other: each has a priority class, and the classes share a number of export slots, processing slots, bytes of memory and bytes of disk. For one stream to one destination, use a channel from `Elastic.Channels` directly.

## A pipeline in one screen

```csharp
using Elastic.Channels;
using Elastic.Ingest.Pipelines;

var host = new PipelineHostBuilder(new PipelineHostOptions())
    .AddPipeline<LogLine, LogDoc>("logs", "critical",
        batch => batch.Where(l => l.Level != "debug").Select(Enrich),   // the ETL step: a LINQ query over each batch
        p => p.AddOutput("es", ctx =>
            {
                var options = new IngestChannelOptions<LogDoc>(transport, mapping);
                ctx.Apply(options.BufferOptions);                       // the class's export slots, concurrency and clock
                options.BufferOptions.Spool = ctx.OpenSpool();          // optional: a disk spool on the host's disk budget
                var channel = new IngestChannel<LogDoc>(options);
                return new DirectOutput<LogDoc>(channel, c => channel.WaitForDrainAsync(TimeSpan.FromSeconds(10), c), channel);
            }, spooled: true)
            .MeasuredBy(l => l.Message.Length))                         // the size of an event, for the memory budget
    .Build();

await host.StartAsync(ct);                                              // or add the host as an IHostedService
var logs = host.Get<LogLine, LogDoc>("logs");
logs.TryWrite(line);                                                    // one event
await logs.WriteBatchAsync(page, ct);                                   // or a batch
await host.StopAsync(ct);                                               // drains: inputs, processors, outputs
```

`Build()` checks the whole configuration before it creates a budget, a channel or a directory, and reports every broken rule at once (see [the checks](#the-checks)).

## The two ways in

| Way in | Use it for | What happens |
|---|---|---|
| `WriteBatchAsync(batch)` | a caller that already has a batch: a file tailer, a consumer that read a page, a bulk request that came in | The processor runs on the caller's thread, under the limits of the class, and the outputs have the result before the call returns. No channel is created. |
| `TryWrite(event)`, `WaitToWriteAsync(event)` | single events | A channel batches them by count, size and age, then the processor runs on its loop. The channel is created on the first call. |

A pipeline may be written to both ways, and its concurrency is one limit. What the caller feels is the backpressure of everything behind it: a slow output, the processing slots of the class and the memory budget.

An input that pulls is declared with `AddInput(name, run)`: a loop `(IPipelineWriter<TIn> pipeline, CancellationToken ct) => Task` that reads from somewhere and writes to its pipeline. The host starts it after every output is up, so the spools of an earlier run are already sending, restarts it when it throws (the wait doubles from `InitialBackoff` to `MaxBackoff`, with optional `Jitter`), and stops it before anything is drained.

## Processors

A processor is a synchronous `BatchProcessor<TIn, TOut>(ReadOnlySpan<TIn> input, List<TOut> output)`: it runs where the batch is handed over and has no loop, channel or wait of its own.

| Shape | How |
|---|---|
| `in -> map -> out` | `Processors.Map(x => y)` |
| `in -> filter -> out` | `Processors.Filter(x => keep)` |
| one event to many | `Processors.FlatMap(x => many)` |
| a query over the batch | `Processors.Linq(batch => ...)`, or the `AddPipeline` overload that takes the query |
| `in -> a -> b -> out` | `a.Then(b)`: one processor, no hop between the steps |
| no step | `Processors.Identity<T>()` |
| outputs only | `AddOutputPipeline`, written to with `WriteAsync(batch)` |

## Outputs

An output is an `IPipelineOutput<T>`; `DirectOutput<T>` wraps any `ChannelWriter<T>`, so every channel of Elastic.Channels plugs in. The fan-out calls `TryWrite` on each output and waits only when one is full, so a pipeline whose outputs have room awaits nothing. `AddOutput(name, create, concurrency, spooled)` takes a factory that gets an `OutputContext`:

- `ctx.Apply(bufferOptions)` sets the shared export limiter, the class's guarantee, the concurrency and the clock of the host;
- `ctx.OpenSpool()` makes the spool of this output, in its own directory under `SpoolDirectory`, on the disk budget of the host, with the guarantee, weight, ceiling and full mode of its class. See [`Elastic.Channels.DiskSpooling`](https://www.nuget.org/packages/Elastic.Channels.DiskSpooling).

`spooled: true` tells the checks that the output opens a spool, so that the disk guarantee of its class is counted.

**Where durability starts.** `TryWrite` on an output returns when the event is in the output's buffer. With a spool it is on disk when the channel flushes the batch, at the latest `OutboundBufferMaxLifetime` later. This layer does not promise durability at the call.

## Priority classes and budgets

A class (`critical`, `normal` and `bulk` by default) is a name with, per budget, a guarantee, a weight and a cap. A pipeline names its class, and its channels take their defaults from it.

| Budget | Option | Unit | What a class gives |
|---|---|---|---|
| Export | `ExportSlots` | an export in flight | `ExportGuaranteePerChannel`, `MaxConcurrency` |
| Processing | `ProcessSlots` | a batch being processed | `ProcessGuaranteePerChannel`, `MaxConcurrency` |
| Processing time | `MaxCpuCores`, `CpuBurst` (per class, optional) | a second of processor time | a share in cores, for all pipelines of the class together |
| Memory | `MemoryMaxBytes` (optional) | a byte of the estimate of an event | `MemoryGuaranteePerPipelineBytes`, `MemoryWeight` |
| Disk | `DiskMaxBytes`, `SegmentBytes` | a spool segment | `SpoolGuaranteeSegments`, `SpoolWeight`, `SpoolMaxBytes`, `SpoolFullMode` |

A guarantee is a reservation, not a priority order: what is guaranteed to a class is kept free for it while it holds less, and a class borrows what nobody guarantees, in proportion to its weight. A class that borrowed gives back as it releases; the budget never takes it away. `Priority` only decides the order of the drain when the host stops: the highest first, so that when the stop is cut short, what is left unflushed is the lowest class's.

```json
{
  "Pipelines": {
    "ExportSlots": 16, "ProcessSlots": 4, "MemoryMaxBytes": 268435456,
    "DiskMaxBytes": 1073741824, "SegmentBytes": 16777216, "SpoolDirectory": "/var/lib/myapp/spool",
    "Classes": {
      "critical": { "ExportGuaranteePerChannel": 4, "ProcessGuaranteePerChannel": 2, "MaxConcurrency": 4, "Priority": 2, "SpoolFullMode": "Wait" },
      "bulk":     { "ExportGuaranteePerChannel": 1, "ProcessGuaranteePerChannel": 1, "MaxConcurrency": 2, "Priority": 0, "SpoolFullMode": "DropOldest", "MaxCpuCores": 0.5 }
    }
  }
}
```

When `Classes` is in the configuration, the classes in it are the classes of the host: the default ones are not added to them.

**Memory.** With `MemoryMaxBytes` set, every pipeline must say how big an event is (`MeasuredBy`). An event is charged when it is admitted and given back when its batch has been through the processor and taken by every output. `TryWrite` returns `false` when the class has no room, `WaitToWriteAsync` waits, and `WriteBatchAsync` waits for the room of the whole batch. The size is an estimate and not the heap, the buffers of the output channels are not charged, and an event instance must not be in flight twice at once.

**Processing time.** `MaxCpuCores` is a token bucket of processor time on the clock of the host: half a core is half a second a second, and a class may save up to `CpuBurst` of it. A batch is debited the time its processor took, and the next batch of the class waits when the class is in debt. It is cooperative: a processor that blocks on something other than the CPU is debited for the wait, and the hard limit is the container's.

### The checks

`PipelineHostGuards` runs inside `Build()`. It fails when a class is not configured or a channel asks for more concurrency than its class allows; when the export or processing guarantees of all channels add up to more than `ExportSlots` or `ProcessSlots`; when a memory budget is set and a pipeline has no `MeasuredBy`, or the guarantees exceed `MemoryMaxBytes`; and when a spool's class guarantees fewer than three segments, allows less than three segments, or the guarantees of all spools exceed the segments of `DiskMaxBytes`. A configuration it accepts cannot make a limiter throw at registration and cannot starve a class that has a guarantee.

## Hosting and configuration

```csharp
services.AddPipelineHost(configuration.GetSection("Pipelines"), (builder, sp) =>
    builder.AddPipeline<LogLine, LogDoc>("logs", "critical", Enrich, p => p.AddOutput("es", ctx => MakeOutput(ctx, sp))));
```

This registers one `PipelineHost`, built when first asked for, with the `TimeProvider` of the container as its clock, and the same instance as an `IHostedService`. `PipelineHostConfiguration.Read` reads the section strictly: an unknown key (the standard binder ignores `MaxConcurency`, and the limit it was meant to set is then silently not applied), a value of the wrong type, a number that is not a member of an enum, and a section where a value is expected are all errors, reported together with their paths.

**Start and stop.** Start: the outputs first (a spool with a backlog sends it without a write), then the inputs. Stop: the inputs are cancelled and awaited, then each pipeline is drained through its processor and its outputs, highest `Priority` first, within `DrainTimeout` (30 s), and the spools write their final checkpoints.

## What it exposes

`Pipeline<TIn, TOut>` has `ProcessedBatches`, `ProcessedEvents`, `ProducedEvents`, `ProcessingTime`, `CpuThrottledBatches`, `CpuThrottledTime`, `MemoryHeldBytes`, `MemoryRefusals`, and `Inputs` with how often each was started and what it failed with. The host exposes its limiters and budgets (`ExportLimiter`, `ProcessLimiter`, `MemoryBudget`, `DiskBudget`); `BudgetRateLimiter` presents a budget as a `PartitionedRateLimiter<string>`, so that a middleware or a handler can draw on the same budget. Everything the host creates uses its `TimeProvider`, so a test with a fake clock sees every wait.

## What is not here

- Not packed: the design has to be used first.
- A memory lease per batch on the single-event path: `TryWrite` takes a lease per event, which allocates about 66 bytes, because that is the only way to charge the exact bytes in flight. `WriteBatchAsync` takes one lease for the whole batch, and is the way to push when that matters.
