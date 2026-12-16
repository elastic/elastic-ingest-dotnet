---
navigation_title: Pipeline host
---

# A pipeline host on channels

How a process that hosts many pipelines (the shape of Beats: inputs, an ETL step, outputs) is built from `Elastic.Channels`: priority classes, budgets that are shared between pipelines, and the pieces that make them compose.

:::{note}
**Status: preview.** The code is in `src/Elastic.Ingest.Pipelines` and `examples/Elastic.Ingest.Pipelines.Example`. The package is not packable yet. What is not built is listed at the end.
:::

## The shape

A pipeline is always `in -> processor -> out`. The shapes people ask for are all that:

| Shape | How |
|---|---|
| `in -> map -> out` | `Processors.Map` |
| `in -> filter -> out` | `Processors.Filter`: a map that drops |
| `in -> out` | `Processors.Identity` |
| `in -> a -> b -> out` | `Then`: one processor, no hop between the steps |
| a query over the batch | `Processors.Linq`, or the `AddPipeline` overload that takes a `Func<IEnumerable<TIn>, IEnumerable<TOut>>` |
| `[ out ]` | `AddOutputPipeline`: outputs without an input or a processor |

```mermaid
flowchart LR
  b["WriteBatchAsync(batch)"] --> core
  s["TryWrite / WaitToWriteAsync (one event)"] --> ch["input channel: count, size, age"]
  ch --> core
  subgraph core["pipeline core"]
    g["the pipeline's concurrency"] --> sl["a processing slot of its class"] --> p["processor: drop, split, enrich"]
  end
  p --> f["fan-out to every output, TryWrite first"]
  f --> o1["output channel (may have a spool)"]
  f --> o2["output channel"]
```

### Does the input have to be a channel?

No, and only one of the two ways in uses one. A channel is what turns single events into batches: it holds them until a count, a size or an age is reached. A caller that already has a batch (a file tailer, a consumer that read a page, a bulk request that came in) has no use for that, so `Pipeline.WriteBatchAsync` runs the processor on the caller's thread, under the same limits, and the outputs take the result before it returns. A pipeline that is only written to in batches never creates a channel: `Pipeline.InputChannel` is `null` until the first `TryWrite`, and a channel that does not exist has no loops, no timer and no registration. The same core (the concurrency of the pipeline, a processing slot, the counters, the memory budget) serves both ways in, so a pipeline can be written to both ways and its concurrency is one limit.

What the caller feels is the backpressure of everything behind it: a slow output, the processing slots of the class, and the memory budget.

## Which part is which construct

| Concern | What is used | How |
|---|---|---|
| Input to output | `ChannelWriter<T>` | The fan-out calls `TryWrite` on the output and awaits `WaitToWriteAsync` only when it is full, so a pipeline whose outputs have room awaits nothing. |
| The ETL step | a synchronous delegate, `BatchProcessor<TIn,TOut>` | Runs where the batch is handed over. No loop, channel or wait of its own, which is why a processor is not a background service. |
| Batching single events, retries, drain | `BufferedChannelBase` | Unchanged. |
| Disk spool | `BufferOptions.Spool` of the output channel | The channel does it, see [the disk spool](disk-spool.md). `OutputContext.OpenSpool()` makes the spool of an output, in its own directory and as large as its class allows. |
| Processing and export slots | `ExportConcurrencyLimiter` | One limiter per budget; the class's guarantee for each channel or pipeline. |
| Memory | `GuaranteedBudget`, weighted | In bytes of an estimate, see below. |
| Anything written against `System.Threading.RateLimiting` | `BudgetRateLimiter` | A `PartitionedRateLimiter<string>` over the class registrations of a budget, so a middleware or a handler can draw on the same budget. |
| Lifecycle | `IHostedService` | Starts the outputs (a spool with a backlog sends it without a write), and on stop drains each input through the processors and then its outputs, highest `Priority` first. |
| Time | `TimeProvider` | Everything the host creates is given the clock of the host. The tests use a fake one and nothing sleeps. |

## Priority classes and budgets

A class (`critical`, `normal` and `bulk` by default) is a name with, per budget, a guarantee, a weight and a cap. A pipeline names its class and its channels take their defaults from it. `ExportMaxConcurrency` of a channel, or `processConcurrency` of a pipeline, is how many exports or batches run at once, and it may be lowered below the cap of the class and never raised.

| Budget | Total | Unit | The class gives | Enforced by |
|---|---|---|---|---|
| Export | `ExportSlots` | an export in flight | guarantee per output channel, a cap | `ExportConcurrencyLimiter` |
| Processing | `ProcessSlots` | a batch being processed | guarantee per pipeline, a cap | `ExportConcurrencyLimiter` |
| Processing time | `MaxCpuCores` of the class (optional) | a second of processor time | a share in cores and a burst, for all pipelines of the class together | a token bucket on the host's clock (`CpuBudget`) |
| Memory | `MemoryMaxBytes` (optional) | a byte of the estimate of an event | guarantee per pipeline, a weight | `GuaranteedBudget` (`BudgetOrder.Weighted`) |
| Disk | `DiskMaxBytes` | a segment (`SegmentBytes`) | `SpoolGuaranteeSegments` and `SpoolWeight` for each spool, `SpoolMaxBytes` as its ceiling, `SpoolFullMode` | `GuaranteedBudget` (`BudgetOrder.Weighted`), taken by the spool itself (`DiskSpoolOptions.Budget`) |

The guarantee is a reservation, not a priority order: what is guaranteed to a class is kept free for it while it holds less, so a lower class that fills the budget fills what the others do not guarantee. A class that borrowed gives back as it releases; the budget does not take it away.

### Processing time

`MaxCpuCores` on a class is a token bucket of processing time: half a core is half a second of processor time a second, and a class may save up to `CpuBurst` of it (one second by default). A batch is debited the time its processor took, and the next batch of the class waits only when the class is in debt, for the debt divided by the cores. The wait comes before the batch takes its place and its slot, so a class that waits holds nothing that others need, and there is no timer while a class is within its share. It is cooperative and measured as elapsed time in the processor, so a processor that blocks on something other than the CPU is debited for the wait; the hard limit is the container's. `Pipeline.CpuThrottledBatches` and `CpuThrottledTime` say how often and how long.

### Memory

With `MemoryMaxBytes` set, every pipeline says how big an event is (`MeasuredBy`). An event is charged when it is admitted and given back when its batch has been through the processor and taken by every output. `TryWrite` returns `false` when the class has no room, as it does for a full buffer, `WaitToWriteAsync` waits, and `WriteBatchAsync` waits for the room of the whole batch. What is not covered, and is documented where it is declared: the size is an estimate and not the heap, the buffers of the output channels are not charged (their own sizes bound them), and an event instance must not be in flight twice at once (the single event path keys the charge on the instance).

### Disk

The spools of a host share `DiskMaxBytes`, counted in segments of `SegmentBytes`: `PipelineHost.DiskBudget` is a `GuaranteedBudget` of `DiskMaxBytes / SegmentBytes` units, and every spool opened with `OutputContext.OpenSpool` registers in it with the `SpoolGuaranteeSegments` and `SpoolWeight` of its class. A spool takes a segment when it opens one and gives it back when the segment is deleted, so the budget holds exactly the segments of all spools. A segment that is not guaranteed is borrowed from what the others do not use, in proportion to the weights. When the disk is spent, what a spool does depends on its `SpoolFullMode`: `Wait` waits for a segment, `DropNewest` refuses the batch, and `DropOldest` evicts its own oldest segment, and is asked to give back segments it borrowed when a spool inside its guarantee needs one. `SpoolMaxBytes` stays as the ceiling of one spool, and the ceilings may add up to more than the disk. The guarantees may not: they are what a class is promised however full the disk is.

### The checks

`PipelineHostGuards` runs when the host is built, before any budget, channel or directory is created, and reports every broken rule at once:

- the class of every channel is configured, and a channel's concurrency is within the cap of its class;
- the export guarantees of all output channels add up to no more than `ExportSlots`, the processing guarantees to no more than `ProcessSlots`;
- with a memory budget, every pipeline has a size estimate, and the guarantees add up to no more than `MemoryMaxBytes`;
- every spool of a class is guaranteed at least three segments and may grow to at least three (two to write and read, and the dead letter queue's share), and the guarantees of all spools together fit the segments of `DiskMaxBytes`.

A configuration the checks accept cannot make a limiter throw at registration, and cannot starve a class that has a guarantee.

## Inputs that pull

`AddInput(name, run)` on a pipeline declares a loop `(IPipelineWriter<TIn> pipeline, CancellationToken ct) => Task` that reads from somewhere and writes batches (or single events) to its pipeline. The host starts every output first, so the spools of a former run are sending before anything new is read, then the inputs; and on stop it cancels every input and waits for the loops first, so nothing is written while the pipelines are drained. A loop that throws is started again after a wait that doubles from `InitialBackoff` to `MaxBackoff`, on the clock of the host, and starts over from the short wait when the run before the failure lasted `HealthyAfter`. A loop that returns is finished and stays so. `Pipeline.Inputs` says how often each was started and what it failed with, and `OnFailure` is called with every exception. A pipeline's failing input does not touch another pipeline. `Jitter` (0 to 1, default 0: none) takes a random part off each wait so that inputs that failed together do not start again together: 0.5 makes a wait of two seconds anything from one to two. The waits still double from the length without jitter.

## Configuration

`services.AddPipelineHost(configuration.GetSection("Pipelines"), (builder, services) => ...)` registers one `PipelineHost`, built when first asked for, with the `TimeProvider` of the container as its clock, and the same instance as an `IHostedService`. The options are read by `PipelineHostConfiguration.Read`, which is strict: a key that is not an option (the standard binder ignores `MaxConcurency`, and the limit it was meant to set is then silently not applied), a value of the wrong type, a number that is not a member of an enum, and a section where a value is expected are all errors, reported together with the path of each. Numbers are read with the invariant culture and keys without regard to case. When `Classes` is in the configuration, the classes in it are the classes of the host and the default ones are not added to them.

## What it found

**The limiter generalises.** `GuaranteedBudget` is the algorithm of `ExportConcurrencyLimiter` for any number of units, and the limiter is now a wrapper over it with its properties unchanged. A request for many units that is passed over can starve behind smaller ones. It does not matter for slots (always one) and would for bytes, which is why a batch's memory is one request.

**With the spool in the channel, an output is just a channel.** The first version had a `SpooledOutput` that appended to a spool, replayed it into a channel, and needed the channel to say when an export ended. With the spool a feature of the channel, none of that is needed: a spooled output is a channel with `BufferOptions.Spool` set, and a pipeline neither knows nor cares.

**The durability point is the channel's flush.** `TryWrite` on an output returns when the event is in its buffer. It is on disk when the channel flushes the batch, which is at the latest `OutboundBufferMaxLifetime` later. A caller that must not lose the batch it handed over has `WriteBatchAsync`, and a pipeline whose outputs have spools, and still only knows the outputs took it into their buffers: durability at the call is not a promise of this layer.

**Time had to be the host's.** The processing time of a pipeline was measured with `Stopwatch`; a clock in a test could not see it. It is read from the `TimeProvider` now, and so is everything else in the package.

## What is not here

- A per-event memory lease on the single event path. It was measured: admitting an event allocates about 66 bytes (the lease and its entry in the table that finds it again), releasing it allocates nothing (net10.0, 100,000 events, steady state, measured with `GC.GetAllocatedBytesForCurrentThread`; not part of the test suite). That is small next to the event itself, so it is kept: it is the only way to charge the budget the exact bytes of what is in flight. A lease per batch is cheaper and costs exactness; `WriteBatchAsync` already takes one for the whole batch, and is the way to push when the allocation matters.
