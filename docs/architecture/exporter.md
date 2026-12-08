---
navigation_title: Exporter
---

# The exporter and its two fronts

A channel does two jobs. It *feeds* an export (buffers pushed events, batches them by size and age) and it *exports* (retries, backs off, calls back, counts, takes a slot of the shared limit, informs the adaptive controller). Loading a bounded source (`IEnumerable<T>`, `IAsyncEnumerable<T>`) needs the second job and almost none of the first: the caller already controls the reading, the source ends, the call returns a result and takes a token.

This page is the specification of the split. The properties in `tests/` are written from it.

## Shape

```mermaid
flowchart LR
    subgraph Push["Push front (the channel)"]
        W["TryWrite / WaitToWrite"] --> IB[InboundBuffer] --> OB[OutboundBuffer] --> L[consume loop]
    end
    subgraph Pull["Pull front (one call)"]
        S["IEnumerable / IAsyncEnumerable"] --> BP["BatchPump<br/>pooled batches, bounded Channel&lt;Batch&gt;"] --> WK["workers"]
    end
    L --> G
    WK --> G
    subgraph Engine["Exporter (one per channel)"]
        G["Export gate<br/>target = ExportConcurrencyTarget"] --> A["attempt loop<br/>retry, backoff, callbacks, metrics,<br/>shared slot, adaptive observation"]
    end
    A --> X["ExportAsync (the channel's transport)"]
```

- The **exporter** is everything that is policy: the attempt loop of `ExportBufferAsync`, the callbacks, the metrics, the slot of the shared limiter, the adaptive observation, the in-flight counter and the gate. One per channel.
- The **push front** is the channel as it is: two buffers, the consume loop, the flush timer, the lifecycle of [channel-lifecycle](channel-lifecycle.md).
- The **pull front** is a pump that lives for one call: no buffer beyond the batches in flight, no timer except the age of a partial batch, no lifecycle.

`BulkSender` is a third consumer of the pump: it has its own send-and-retry (it returns a response aligned with the request, which the event level retry of the exporter cannot express), so it plugs that in as the "export one batch" step and shares only the pumping.

## Where it differs today

| | `channel.IngestAllAsync` | `BulkSender.IngestAllAsync` |
|---|---|---|
| Batching | `BatchExportSize`, pooled | `IngestAllOptions.BatchSize` (1,000), arrays are sliced, everything else is copied into rented arrays |
| Concurrency | `MaxConcurrency` (own `_inflight` list; ignores `ExportConcurrencyTarget`, the push gate and the shared limiter's decisions) | `Environment.ProcessorCount` |
| Retry | the channel's | `BulkRetryPolicy` of the sender, overridable per call |
| Cancellation | stops reading; exports run on the channel's token (`ctx` is not passed on) | stops reading and cancels sends |
| Failures | counts (`Exhausted`) | every failure with its position, unbounded (now capped, see below) |
| Progress | none | none |

## The pump

`BatchPump<T,TResult>` (internal) is the one loop of both pull fronts. It reads the source into pooled batches (`BatchSize`; an array handed to a sender is sliced, not copied), keeps at most `limit()` exports of its own in flight, optionally hands over a partial batch older than a maximum age, and reaps finished exports one at a time, so the result of a batch is reported to the caller serially. How a batch is exported is the caller's delegate; a channel also passes an `admit` step, which enters the shared gate before the export starts.

It differs from the plan's sketch in one respect: in flight is a bounded list reaped with `Task.WhenAny`, not a bounded `Channel<Batch>` with a worker per slot. The workers would add a queue and a second place the limit lives without bounding memory any better: batches alive are at most the limit plus the one being filled.

The export of a batch is started off the thread that reads the source (`Task.Yield`): an export serializes its whole batch before it first waits, so started inline every batch would be serialized on the reader, one after the other. Measured before and after: a pulled channel went from about 0.4M to 1.0M documents per second at 4 requests in flight, and a sender from 0.58M to 1.7M.

A batch's array belongs to the pump until the export lets go: the pump gives it back when the export ends, however it ends, unless the export `Detach`ed it (the channel's outbound buffer returns it itself) or released it earlier (the sender, once the request is serialized).

## Pull run

```mermaid
stateDiagram-v2
    [*] --> Reading
    Reading --> Reading: batch full or aged, handed to a worker
    Reading --> Draining: source ended
    Reading --> Faulting: source threw or a worker faulted
    Reading --> Cancelling: token cancelled
    Draining --> Completed: every batch settled
    Faulting --> Faulted: in flight batches settled
    Cancelling --> Cancelled: in flight batches settled
    Completed --> [*]
    Faulted --> [*]
    Cancelled --> [*]
```

`Completed` returns the result. `Faulted` rethrows the first fault. `Cancelled` throws `OperationCanceledException`. In every end state every batch that was handed to a worker has settled and every pooled array was returned.

## Invariants

1. **Every item ends exactly once** per front: exported, exhausted (retries spent), dropped or abandoned. A pulled item is never also counted by the push front.
2. **Exports running never exceed `ExportConcurrencyTarget`** across both fronts, because both go through the one gate. While the adaptive controller lowers the target, a pull run follows it.
3. **Pooled arrays: rent = return** on every path (completed, faulted, cancelled, a source that throws in the middle of a batch, a worker that throws).
4. **Batches alive ≤ workers + queue capacity**. The reader waits on the bounded queue; a source is never read ahead of the exporters by more than that.
5. **First fault wins.** Later faults are observed and discarded; the call throws the first. Batches already handed to a worker are awaited before the call ends, so nothing outlives it.
6. **Cancellation reaches the exports**: the token of the call is linked into every export of the run, so cancelling stops in-flight requests, not only the reading.
7. **Order**: with one worker, batches are exported in source order. With more, only the position reported with a failure is ordered.
8. **A partial batch is not held hostage**: once older than `OutboundBufferMaxLifetime` on the channel's `TimeProvider` it is handed to a worker, also while the source is slow.
9. **The result equals what the callbacks saw**: `Read`, `Batches` and the counts are the sums over the batches that settled, and progress ends equal to the result.

Time goes through `BufferOptions.TimeProvider`; tests use the fake clock.

## Defaults

| Setting | Decision |
|---|---|
| Batch size | The channel: `BatchExportSize`. The sender: `IngestAllOptions.BatchSize`, 1,000. Unchanged. |
| Concurrency | One default for both: `Math.Min(calculated, DefaultMaxExportConcurrency)` for a channel (as the push front), and `DefaultMaxExportConcurrency` (128) for the sender. The processor count of a machine says nothing about how long an export waits for the server ([export concurrency](export-concurrency.md)); the bounded queue keeps memory to workers × batch. |
| Retry | The channel's policy for a channel; the sender's `BulkRetryPolicy` for a sender. Unchanged. |
| Failures | `OnRejected` per batch as it settles; `Failures` of the result capped by `MaxRecordedFailures` (1,000) with `FailuresTruncated`. |

## Streaming updates

`IngestAllAsync` returns when the run is over. `IngestAllProgressAsync` is the same run as an `IAsyncEnumerable`: it yields while the run goes, so a caller can `await foreach` and show progress, or stop early. There is no wrapper that turns the stream back into a result, the other method is that.

- A channel yields `IngestProgress`. A sender yields `BulkIngestUpdate`: the progress and the failures of the batch that settled.
- One update per settled batch, and one last update that is the end state: its counts equal the `IngestAllResult` the other method returns (invariant 9). In the sender's last update `Failures` is empty, every failure came with its batch.
- The run starts on the first `MoveNextAsync`. Stopping the enumeration (a `break`, a disposed enumerator) or cancelling the token cancels the run, and the enumeration returns only when every batch handed to an export has settled.
- A fault is thrown by the enumeration after the updates reported before it have been read.
- The queue between the run and the consumer is unbounded: callbacks never wait for the consumer, so a slow consumer delays only itself. It holds one small update per settled batch.
- `OnProgress` and `OnRejected` of the options are still called, before the update is yielded.

## Decisions that were open

- **What `OnRejected` carries.** A channel already has `ServerRejectionCallback` (`(event, response item)` pairs) and a pull run fires it like a push does: no second callback on channels. The sender's `OnRejected` carries `BulkIngestFailure` (position and final response item), because a sender has positions and no event type to pair with.
- **Progress** is `OnProgress(IngestProgress)` with read, batches, exported, exhausted and rejected so far; called after each batch settles, never concurrently.
- **Orchestrator pull** is push-fed: batches go through `WaitToWriteManyAsync`, then `CompleteAsync` runs the drain and the alias swap once. A pump per target would duplicate that lifecycle.

## Phases

Each is its own pull request, in this order: small fixes that need no restructuring (the token, the gate, the docs, the default), the exporter extracted behind identical behaviour, lazy start of the push front (the `NotStarted` state is added to the lifecycle diagram then), the pump, progress and failures, the orchestrator, the benchmark and the docs.
