---
navigation_title: Channel lifecycle
---

# Channel lifecycle

A buffered channel accepts items until it is completed, finishes the items it accepted, and is then done. These are the states, and what ends an item.

## The channel

<!-- spec:channel-phase -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Write"| n1;
  n0 -->|"Complete, Drain"| n2;
  n0 -->|"Dispose"| n3;
  n0["Running/None"];
  n1 -->|"Write"| n1;
  n1 -->|"Complete"| n4;
  n1 -->|"Drain"| n5;
  n1 -->|"Dispose"| n6;
  n1["Running+items/True"];
  n2 -->|"Write, Complete"| n7;
  n2 -->|"Drain"| n2;
  n2 -->|"Dispose"| n8;
  n2["Drained/True"];
  n3 -->|"Write, Complete, Drain"| n9;
  n3 -->|"Dispose"| n3;
  n3["Disposed/None"];
  n4 -->|"Write, Complete"| n10;
  n4 -->|"Drain"| n5;
  n4["Completing+items/True"];
  n5 -->|"Write, Complete"| n11;
  n5 -->|"Drain"| n5;
  n5 -->|"Dispose"| n12;
  n5["Drained+items/True"];
  n6 -->|"Write, Complete, Drain"| n13;
  n6 -->|"Dispose"| n6;
  n6["Disposed+items/None"];
  n7 -->|"Write, Complete"| n7;
  n7 -->|"Drain"| n2;
  n7 -->|"Dispose"| n8;
  n7["Drained/False"];
  n8 -->|"Write, Complete"| n14;
  n8 -->|"Drain"| n15;
  n8 -->|"Dispose"| n8;
  n8["Disposed/was-drained/None"];
  n9 -->|"Write, Complete, Drain"| n9;
  n9 -->|"Dispose"| n3;
  n9["Disposed/False"];
  n10 -->|"Write, Complete"| n10;
  n10 -->|"Drain"| n5;
  n10["Completing+items/False"];
  n11 -->|"Write, Complete"| n11;
  n11 -->|"Drain"| n5;
  n11 -->|"Dispose"| n12;
  n11["Drained+items/False"];
  n12 -->|"Write, Complete"| n16;
  n12 -->|"Drain"| n17;
  n12 -->|"Dispose"| n12;
  n12["Disposed+items/was-drained/None"];
  n13 -->|"Write, Complete, Drain"| n13;
  n13 -->|"Dispose"| n6;
  n13["Disposed+items/False"];
  n14 -->|"Write, Complete"| n14;
  n14 -->|"Drain"| n15;
  n14 -->|"Dispose"| n8;
  n14["Disposed/was-drained/False"];
  n15 -->|"Write, Complete"| n14;
  n15 -->|"Drain"| n15;
  n15 -->|"Dispose"| n8;
  n15["Disposed/was-drained/True"];
  n16 -->|"Write, Complete"| n16;
  n16 -->|"Drain"| n17;
  n16 -->|"Dispose"| n12;
  n16["Disposed+items/was-drained/False"];
  n17 -->|"Write, Complete"| n16;
  n17 -->|"Drain"| n17;
  n17 -->|"Dispose"| n12;
  n17["Disposed+items/was-drained/True"];
  info["states: 18<br/>transitions: 70<br/>depth: 4<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:channel-phase -->

- **NotStarted.** The channel was built and nothing was written. No thread runs and no timer is armed, so a channel that is only pulled from (`IngestAllAsync`) or never used costs nothing. `WaitForDrainAsync` returns `true` at once; `Dispose` does not wait for loops that never ran; a write after completion or disposal does not start them. A channel with a [disk spool](disk-spool.md) is the one exception: when recovery finds records left by an earlier run, the loops start without a write, to export them. A drain (`WaitForDrainAsync`, `TryComplete`) that is asked for while the spool is still recovering is remembered and applied once recovery has started the loops: the channel does not move to Completing before it knows whether there is a backlog to export.
- **Running.** The first `TryWrite` or `WaitToWriteAsync` started the two loops (once, however many writers race: a compare-and-swap out of `NotStarted`, taken under the lock `Dispose` also takes, so a channel is never started while it is disposed). `TryWrite` and `WaitToWriteAsync` accept items.
- **Completing.** The inbound channel is closed. The items that were accepted are still moving through the inbound buffer, the outbound channel and the exports.
- **Drained.** Every accepted item reached an end. `WaitForDrainAsync` returns `true`.
- **Disposed.** Terminal. A waiter for the drain is released with `false`, unless the channel had drained.

The transitions are compare-and-swap on one value, so two threads cannot both move the channel on.

## The export gate

One loop reads the buffers the inbound side filled and starts their exports. It is the only reader, so its steps do not overlap. For each buffer, in this order:

1. If the channel is cancelled, the loop ends with an `OperationCanceledException` before another export starts.
2. It enters the gate: it waits while as many exports run as the target allows (the target is `MaxConcurrency` unless adaptive concurrency lowers it).
3. It starts the export of the buffer, on the thread pool, and keeps its task to await when the outbound channel completes. The export leaves the gate when it ends, however it ends.

When the outbound channel is completed, the loop waits for every export it started, and then the channel's outbound side is done.

The gate (`ExportGate`) is shared by both fronts of the channel: a pull run (`IngestAllAsync`, see [the exporter](exporter.md)) enters it before each batch, so pushed buffers and pulled batches together never run more exports than the target.

- **Invariant.** The exports that run at the same time, from both fronts, are at most the target (and the target is at most `MaxConcurrency`). Entering and leaving are paired: a running count that is only changed under the gate's lock.
- **Reaches the limit.** With enough buffers waiting, `MaxConcurrency` exports do run at the same time.
- **A target that moves** holds new exports back until enough finished (it went down) or lets waiting ones in (it went up; the waiters are told).
- **A shared limit** ([export concurrency](export-concurrency.md)) is a second gate, taken inside the export.

## How an item ends

An item is counted when it is accepted, and stops being counted at exactly one of these ends:

| End | What the caller sees |
|---|---|
| Exported | The export returned a response in which the item did not ask to be retried. |
| Exhausted | The retry budget ran out, or the export threw and was not retried. The item is reported through `ExportMaxRetriesCallback`. |
| Dropped by the inbound channel | `BufferItemDropped`, when the full mode drops items. |
| Rejected by the server | `ServerRejectionCallback`. The item was exported, with a status that is not retryable. |
| Abandoned | The export stopped before the item's next attempt: the channel's cancellation token was cancelled, the `BufferOptions.WaitHandle` count was reached, or an exception that did not come from `ExportAsync` cut the export short (a cancelled wait before a retry, a callback or `RetryBuffer` that throws). Only the items still waiting for an attempt are abandoned. No callback reports it. |

The channel is drained when the count reaches zero after completion. Nothing estimates how many exports are left, and nothing polls.

An item that is still in the inbound buffer, the inbound channel or the outbound channel when the channel is cancelled is not held by an export, so it never reaches an end: it stays counted and `WaitForDrainAsync` returns `false`.

## Metrics

Metrics are opt in: set `EnableMetrics` on the channel options. The channel then owns a `System.Diagnostics.Metrics.Meter` named `Elastic.Channels` and disposes it with the channel, so a measurement taken after `Dispose` is dropped. Every measurement carries the tag `channel`, which is `MetricsName` or the channel's type name, and the tags of `MetricsTags`. Two channels are told apart by that tag.

The instruments have no state of their own. The counters add up at the places this page already marks, and the two gauges read counters the channel keeps for the lifecycle anyway.

| Instrument | Kind | Counts |
|---|---|---|
| `elastic.channels.items.published` | counter | items accepted into the inbound channel |
| `elastic.channels.items.publish.failed` | counter | writes that were not accepted |
| `elastic.channels.items.ended` | counter | items that reached an end, tagged `end` with `exported`, `exhausted`, `dropped` or `abandoned` |
| `elastic.channels.items.retried` | counter | items sent again, counted when the next attempt is scheduled |
| `elastic.channels.items.pending` | gauge | items accepted that have not reached an end (the count of the lifecycle above) |
| `elastic.channels.exports` | counter | calls of `ExportAsync`, tagged `outcome` with `response` or `exception` |
| `elastic.channels.exports.inflight` | gauge | exports running |
| `elastic.channels.exports.target` | gauge | exports that may run at once now: `MaxConcurrency`, or the target of [adaptive concurrency](adaptive-concurrency.md) |
| `elastic.channels.exports.target.changes` | counter | changes of that target, tagged `direction` with `decrease` or `increase` |
| `elastic.channels.exports.slots.held` | gauge | slots of the shared [export limiter](export-concurrency.md) this channel holds; only a channel with a `SharedExportLimiter` has it |
| `elastic.channels.export.items` | histogram | items per call of `ExportAsync` |
| `elastic.channels.export.duration` | histogram | seconds per call of `ExportAsync`, on the channel's `TimeProvider` |
| `elastic.channels.buffer.duration` | histogram | seconds a buffer waited between its first write and its flush |
| `elastic.channels.writes.blocked` | counter | writes that had to wait for room in the inbound channel |

`exported` is every item of a buffer the export gave a response for in which the item did not ask to be retried, whether or not the server accepted it. A document the server rejected for good is counted as exported, and is separately reported through `ServerRejectionCallback`.

Invariants, and the properties in `tests/Elastic.Channels.Tests/ChannelMetricsProperties.cs` that check them:

1. While the channel is quiet, `items.published` minus the sum of `items.ended` over its tags equals `items.pending`. Items are counted as pending before the write that accepts them, so during a write `pending` can be ahead.
2. After a drain, `items.pending` and `exports.inflight` are 0.
3. `exports.inflight` is never below 0 and never above `MaxConcurrency`.
4. `exports` over both outcomes equals the calls of `ExportAsync`, and the sum of `export.items` equals the items passed to them.
5. With a given retry plan, `items.retried` is the sum over items of the number of times the item asked for a retry within the budget.
6. `items.ended` is recorded before the item stops being counted as pending, so a caller woken by the drain reads it.
7. `exports.target` is always the channel's `ExportConcurrencyTarget`. Without adaptive concurrency it is `MaxConcurrency` and never changes.
8. Every change of the target is counted once, as a `decrease` when it went down and an `increase` when it went up, and nothing else is counted. So the counts of the two directions are the number of observations that moved the target down and up, as the rule of the specification gives them.
9. `exports.slots.held` is the number of slots the channel holds: `1` while one export holds a slot, and `0` after a drain. A channel without a shared limiter has no such instrument.

## The flush timer

A buffer that is not full waits for its lifetime (`OutboundBufferMaxLifetime`). The consumer sleeps in `WaitToReadAsync`, so one timer wakes it. The timer only taps the consumer on the shoulder: on every wake the consumer compares the age of the buffer with its lifetime and decides, so a timer that fires late only delays a flush, and one that fires early or twice only costs a comparison and arms it again. It is armed after every pass that leaves items in the buffer and disarmed when the buffer is flushed.

The clock is `BufferOptions.TimeProvider`, and the age is a timestamp of its monotonic clock. A test passes a `FakeTimeProvider` and moves time itself.

## One export

```mermaid
flowchart TD
    A[Attempt i of ExportMaxRetries + 1] --> B{ExportAsync}
    B -- returns a response --> C{items to retry?}
    C -- none --> Z[Done]
    C -- some, budget left --> D[Backoff, ExportRetryCallback]
    D --> A
    C -- some, budget spent --> X[Exhausted: ExportMaxRetriesCallback]
    B -- throws --> E{ExportRetryOnException says retry, budget left?}
    E -- yes --> D
    E -- no, the default --> X
```

The loop is written once, for any kind of batch. What it needs to know about a batch is four things: how many items it holds, how to send it once, which part of it to try again given the response, and what to tell the callbacks when it runs out of retries or is about to be sent again. A buffered channel supplies those for a segment of events. Everything else, the attempt counter, the backoff, the export gate, the shared export slot, adaptive concurrency, the metrics and the callbacks, belongs to the loop, so a batch of another shape gets all of it by describing itself, and the behaviour is the same for every kind.

An exception that escapes `ExportAsync` is not a response the server gave. The transport retries the failures it models itself and lets an unexpected exception bubble out, so by default the items are given up on and reported, and not sent again with unknown idempotence. Set `BufferOptions.ExportRetryOnException` to say which exceptions are safe to retry for your data.

## The sync orchestrators

`IngestWorkflows.IncrementalSync` and `IngestWorkflows.DeltaSync` are started once.

```mermaid
stateDiagram-v2
    [*] --> NotStarted
    NotStarted --> Starting: StartAsync
    Starting --> Started: StartAsync returned
    Starting --> Failed: StartAsync threw (channels disposed)
    Started --> [*]: Dispose
    Failed --> [*]: Dispose
```

A second `StartAsync` throws. After a failed start there is nothing to write to or complete, and the orchestrator says so. `CompleteAsync` returns `false`, without deleting documents or moving aliases, when a channel did not drain in time.
