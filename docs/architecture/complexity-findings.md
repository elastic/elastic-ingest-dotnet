---
navigation_title: Complexity findings
---

# Where the complexity is

Notes from modernising the channels: what was measured, what was changed because of it, and what was left alone on purpose. The decisions at the end are for the owners.

## What the numbers said

`ChannelBenchmarks` runs 100,000 events through a channel with a no-op export, diagnostics off. Allocated bytes, BenchmarkDotNet short run (the time column is too noisy at that length to quote):

| | `origin/main` | now |
|---|---|---|
| one worker | 18.7 MB | 3.8 MB |
| four workers | 84.8 MB | 9.0 MB |
| writers that wait for room | 84.8 MB | 9.4 MB |

Two things account for it. Every inbound read allocated a `Task.Delay`, a `Task.WhenAny` and an `AsTask`, and left the delay's timer running until it expired. And the old drain polled in 100 ms steps. `RetryBufferBenchmarks` shows the response step for one 5,000 document export: 263,213 B and about 55 µs before, 0 B and 3 ns after when the response says `errors: false`.

The end to end `BulkIngestionBenchmarks` could not resolve changes of this size: their allocation varies by tens of MB between runs of the same code. Micro-benchmarks that call the step directly did.

## Export concurrency

`ExportMaxConcurrency` defaults to `min(InboundBufferMaxSize / OutboundBufferMaxSize, ProcessorCount * 2)`. An export holds its slot for the
whole request, so the slots a channel needs depend on how long the server takes, not on the cores of the client: by Little's law,
throughput is about `slots x batch / latency`.

Measured with `benchmarks/Elastic.Ingest.Elasticsearch.HttpBenchmarks` (1,000 documents per batch, four producers, a server that answers after a
fixed delay and does no work, 18 cores, 100,000 documents). Events per second:

| slots | 5 ms | 50 ms | 200 ms |
|---:|---:|---:|---:|
| 1 | 121,792 | 18,940 | 4,938 |
| 2 | 218,936 | 37,659 | 9,886 |
| 4 | 424,781 | 74,889 | 19,651 |
| 8 | 832,237 | 145,933 | 37,528 |
| 16 | 1,405,576 | 267,671 | 69,721 |
| 32 | 2,202,541 | 482,689 | 123,468 |
| 64 | 2,440,554 | 827,933 | 236,868 |

Reproduce with `--events 100000 --producers 4 --server-delay <ms> --concurrency 1,2,4,8,16,32,64 --batch 1000 --compression off --readonly false`.

What it says:
- Up to at least 64 slots throughput grows with the slots at 50 ms and 200 ms, and the client uses 0 to 6 percent of its CPU. Only at 5 ms does the
  client itself become the limit, between 32 and 64 slots.
- The default is therefore the wrong variable. A 2 core machine gets 4 slots: about 75,000 documents per second at 50 ms and 20,000 at 200 ms, with
  the CPU idle. A 64 core machine gets 100 slots whatever the cluster behind it can take.
- The knee that matters is on the server: the write thread pool, its queue and the 429 answers. This server has none, so the table is an upper bound.
  It was **not measured against a real Elasticsearch**.

Decision: no better fixed number exists, and the cores of the client are the wrong variable. The default no longer includes them: it is the
buffer sizes (`InboundBufferMaxSize / OutboundBufferMaxSize`) up to a ceiling of 128. Two additions follow from the measurement: a limit
shared by several channels ([`ExportConcurrencyLimiter`](export-concurrency.md), opt in) and a limit that follows the server
([`AdaptiveConcurrency`](adaptive-concurrency.md), on by default), which is what keeps the higher default from overloading a cluster.

With the same server, 36 slots (the old default on this 18 core machine) against 100 and 200, events per second: 1,979,645, 2,974,460 and
2,947,822 at 5 ms; 538,876, 991,151 and 1,314,934 at 50 ms.

## What was left alone, and why

- **Sub-batching streams.** `ExportWithSubBatchingAsync` uses two `MemoryStream`s per page, and only when `OutboundBufferMaxBytes` is set. No benchmark shows it among the costs, so it is unchanged.
- **`_taskList`, `_throttleExportTasks`, `LongRunning`.** Small, per channel rather than per event. A pool would add a dependency and, as in `Elastic.Transport`, pooled buffers in memory dumps read as leaks.
- **Synchronous continuations.** Both channels allow them, so completing the inbound channel runs the consumer on the calling thread until its first real `await`. An export that blocks synchronously before awaiting would block the caller of `TryComplete`. Real exports await the transport at once. Switching it off costs a thread hop per wake, so it needs its own measurement.
- **`Zip` returns a `List` of tuples.** It is a protected abstract member, so changing it breaks every subclass. The fast path means it is called only when a response reports errors.
- **Retrying exceptions.** An exception that escapes `ExportAsync` is not retried by default, see the migration notes. The predicate is an opt-in.

## What is still large

`BufferedChannelBase` is 900 lines. It grew because the state is explicit now and carries its documentation; the loop and the lifecycle are each short. `IncrementalSyncOrchestrator` and `DeltaSyncOrchestrator` (about 500 lines each) still hold their option surface and write routing. Their start-up is one `SyncStart`, their completion is a plan of named steps (`SyncCompletion`) with a journal, and the choice of sync mode is a pure function (`SyncModeDecision`).

## Decisions for the owners

1. **`Elastic.Transport` 2.0.** Settled: the repository builds on 2.0.0 from nuget.org.
2. **CI runs the unit tests only.** The four unit test projects run; the integration tests, which need an Elasticsearch or a Kibana, do not.
3. **Merging the two orchestrators' shared code.** Settled: start, completion and the mode decision are shared (see above). Open: a public `IngestWorkflow`/`IngestRun` pair in place of the two orchestrator classes, with presets. It was left out of 1.0 because it would be a rename of types that examples, integration tests and documentation use by name; the orchestrators are the workflow types until then.
4. **AI enrichment** is a separate feature area and is untouched. Its earlier review is gone from the repository: the orphan-cleanup ID mismatch it described is fixed.
5. **`netstandard2.0` and `netstandard2.1`** are still targeted. Dropping them would let the polyfills and the `#if` branches go.
