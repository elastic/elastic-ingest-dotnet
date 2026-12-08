---
navigation_title: Migrating to 1.0
---

# Migrating to 1.0

The channels were rebuilt around explicit states, and the defects that came out of that are fixed. Most code compiles unchanged. These are the changes that can matter, in the order they will bite.

## Behaviour

**An export that throws is not retried by default.** An exception that escapes `ExportAsync` (an unexpected failure, a cancellation, a document that cannot be serialized) used to drop the batch silently on every attempt but the last. The items are now reported on the first exception, through `ExportExceptionCallback` and `ExportMaxRetriesCallback`, and are not sent again, because a retry after an unknown failure can index a document twice when it has no id. To retry the exceptions that are safe for your data, set the new `BufferOptions.ExportRetryOnException`:

```csharp
options.BufferOptions.ExportRetryOnException = e => e is TimeoutException;
```

**`WaitForDrainAsync` answers `true` only when nothing is left.** It used to return `true` while batches still waited behind a running export. It is also truly asynchronous now: it used to block the calling thread for up to the wait before returning its task. Without a `maxWait` the limit is `DrainRequestTimeout` times the exports still to run, plus the `ExportBackoffPeriod` of the retries they may wait for.

**A whole request answered with 429 or 503 is retried.** The channel used to drop the batch. Both statuses say the request was not processed. A 502 or 504 may have reached the server, so those, like any other status, still end the export and report the documents to `ExportMaxRetriesCallback` instead of risking a document indexed twice. When a page is split by `OutboundBufferMaxBytes`, only the sub-batch that failed is retried or rejected, and the results of the others stay with their documents. A sub-batch that got no answer at all is reported as rejected, not retried.

**`CompleteAsync` returns `false` when a channel did not drain.** Both sync orchestrators used to go on, deleting old documents or switching aliases, whatever the drain said. `DrainAllAsync` now returns whether both channels drained.

**`StartAsync` runs once.** A second call throws, and a start that failed leaves an orchestrator that says so instead of a `NullReferenceException`.

**`CompleteAsync` succeeds once.** A second call used to run the alias switch and the delete-by-query again, and a call on a disposed orchestrator still reached the cluster. After `CompleteAsync` returned `true`, completing again throws `InvalidOperationException`, and completing a disposed orchestrator throws `ObjectDisposedException`. A call that returned `false` can be repeated, for instance with a longer `drainMaxWait`. Both orchestrators also wait for the secondary channel to drain before the primary alias moves.

**`TryComplete(error)` ends the channel.** The inbound loop used to spin at 100% CPU.

## Bootstrap

Bootstrapping is a plan of steps now, and there is one way to run it.

- `BootstrapStrategies` is `BootstrapPlans`, and what it returns is a `StepPlan` (`IBootstrapStrategy` and `DefaultBootstrapStrategy` are gone). Pass it where you passed the strategy: `IngestStrategy.Index<T>(tc, BootstrapPlans.IndexWithIlm("policy"))`.
- A custom step derives from `BootstrapStep` instead of implementing `IBootstrapStep`. It reads what it needs from the `IngestContext` (`BootstrapKeys.Inputs`, `IsServerless`, `ChannelHash`) and says what it requires and provides, so a plan refuses steps in the wrong order when it is built. See [steps](../concepts/steps.md).
- `BootstrapContext` is `BootstrapInputs`, and the values steps used to set on it (`ChannelHash`, `MappingConflicts`) are keys of the context.
- `DataStreamLifecycleStep` is gone: the retention is the argument of `DataStreamTemplateStep`, which `BootstrapPlans.DataStream("30d")` passes.
- The provisioning strategies (`IIndexProvisioningStrategy`, `AlwaysCreateProvisioning`, `HashBasedReuseProvisioning`) are removed. Nothing called them; the orchestrators decide to reuse an index themselves.
- The synchronous `BootstrapElasticsearch` and `Refresh` are gone, and so are `GetIndexTemplateMeta`, `ShouldSkipBootstrap`/`ShouldSkipBootstrapAsync` and the protected template helpers of `IngestChannelBase` (`PutComponentTemplate`, `PutIndexTemplate`, `GetDefaultIndexTemplate`, `TemplateName`, `TemplateWildcard` and the rest of the old bootstrap path). `IngestChannel` keeps `GetIndexTemplateMetaAsync`. A logging integration that must not block creates the channel and lets the first export bootstrap.
- **A channel bootstraps itself.** In 0.x nothing created templates or the index unless you called `BootstrapElasticsearch`. Now the first export of a channel runs the bootstrap once, with `BootstrapMethod` of the options (default `Failure`): nothing happens in the constructor, nothing blocks, writes buffer meanwhile, and a bootstrap that fails rejects the documents of that export through the callbacks and is tried again by the next. A `BootstrapElasticsearchAsync` call that succeeded counts, so calling it at startup to fail fast does not make the channel do it twice. Set `BootstrapMethod = BootstrapMethod.None` on a channel whose templates are managed elsewhere or whose credentials cannot manage them: before, that was simply not calling bootstrap. A refused bootstrap (401 or 403) says so in its message. A sync workflow gives its channels the method of `StartAsync`.
- A failing step throws once with `BootstrapMethod.Failure`. With `Silent` nothing is thrown, including an exception a step threw, and the channel reports `false`.

**A completion that failed after it changed the cluster is resumed, not repeated.** Calling `CompleteAsync` again on the same orchestrator used to run every step again. Now the steps that finished (alias swaps, reindexes, deletes) are kept, writes are refused with `InvalidOperationException` until the next `CompleteAsync`, and that call continues at the first step that did not finish. A failure before the first change still starts over. The [state machines](../architecture/state-machines.md) page has the diagram.

**The sync orchestrators are built by `IngestWorkflows`.** `IncrementalSyncOrchestrator<T>` and `DeltaSyncOrchestrator<T>` are internal. Their settings moved from an object initializer to a callback on an options interface (`IIncrementalSyncOptions<T>`, `IDeltaSyncOptions<T>`); the names did not change.

```csharp
// 0.x
using var sync = new IncrementalSyncOrchestrator<Product>(transport, primary, secondary) { ForceReindex = true };

// 1.0
using var sync = IngestWorkflows.IncrementalSync<Product>(transport, primary, secondary, o => o.ForceReindex = true);
```

`IngestWorkflows.DeltaSync` returns `IDeltaIngestRun<T>`, which adds `BackfillRolledOverIndicesAsync`. `o.BatchTimestamp` pins the timestamp of the run (stamped on every document, and it names a rolled-over index to the second); unset it is the time the workflow was created.

**Your own work in a workflow is a step.** `IngestSteps` has `BackfillRolledOver` (what the delta workflow's `BackfillRolledOverIndicesAsync` loop did by hand), `AiEnrichmentInitialize` and `AiEnrich`; the options take them in `PreBootstrapSteps`, `PrepareSteps` and `CompleteSteps` (see [steps](../orchestration/steps.md)). `AddPreBootstrapTask` and `OnPostComplete` still work.

## Removed

- **The legacy channels.** `IndexChannel<T>`, `DataStreamChannel<T>`, `CatalogIndexChannel<T>` and `SemanticIndexChannel<T>`, with their options, `IndexIngestStrategy` and `CatalogIngestStrategy`, are gone. `IngestChannel<T>` with an `ElasticsearchTypeContext` is the one channel for Elasticsearch. [Removed channels](legacy-channels.md) shows how to move each one.
- **`IDocumentIngestStrategy<T>` and its implementations.** Where documents go is data now: `IngestTarget<T>`, created by `IngestTarget.Index`, `IngestTarget.DataStream` and `IngestTarget.WiredStream` (see [targets](../concepts/targets.md)). There is no interface to implement.
- **Types that became internal.** The AI enrichment helpers `ChunkMeta`, `EsqlChunkResult`, `AiIndexTemplate` and `MappingDiff` are no longer public: `AiEnrichmentOrchestrator` and the steps in `IngestSteps` are the API.

## Source

- The enum `IngestSyncStrategy` (`Reindex`, `Multiplex`) is `SyncMode`: it has nothing to do with `IngestStrategy`.
- The `For` is dropped from the factories of `IngestTarget` (`IngestTarget.Index`, `IngestTarget.DataStream`, `IngestTarget.WiredStream`), and `IngestStrategies` is `IngestStrategy` (`IngestStrategy.Context`, `.DataStream`, `.Index`, `.WiredStream`). `IngestTarget<T>` is the data the factories return.
- Parameter names changed to match what they override: `ctx` is `cancellationToken` on `WaitToWriteAsync(CancellationToken)`, `events` is `currentBuffer` and `consumedBufferStatistics` is `statistics` on `RetryBuffer`, and the `@event` of `RetryEvent` and `RejectEvent` is `item`. Positional calls are not affected; a call that names the parameter is.
- `ISyncOrchestrator<T>` is `IIngestRun<T>` (a run is one execution of a workflow), `ISyncOrchestratorContext` is `IIngestRunContext` and `IDeltaSyncOrchestrator<T>` is `IDeltaIngestRun<T>`. `IIngestRun<T>` no longer extends `IBufferedChannel<T>`: it declares `TryWrite`, `WaitToWriteAsync`, `TryWriteMany` and `WaitToWriteManyAsync` itself, and `DiagnosticsListener` is gone (it was always `null` on an orchestrator).
- `IIngestRun<T>.DrainAllAsync` (`ISyncOrchestrator<T>` in 0.x) returns `Task<bool>` instead of `Task`.
- `BufferOptions.TimeProvider` is new (default `TimeProvider.System`). It is the clock of the channel: the age of a buffer, the flush timer, the retry backoff, the wait of `WaitToWriteAsync` and the limit of `WaitForDrainAsync`. A test passes a `FakeTimeProvider`. The `netstandard` targets of `Elastic.Channels` now depend on `Microsoft.Bcl.TimeProvider`.
- `WaitToReadResult` is removed: the inbound loop no longer reads through a delay and a result, it is woken by a timer.
- `ResponseItemsBufferedChannelBase` has a new protected virtual `AllItemsSucceeded(TResponse)`, `false` by default. Override it when your response carries a summary you can trust, and the channel skips matching items to events when nothing failed. `IngestChannelBase` does, from the `errors` flag of the bulk response.
- `Elastic.Channels` also targets `net8.0`, `net10.0` and `net11.0`, and the three libraries target `net11.0`. The build needs the .NET 11 SDK (11.0.100 or a later patch).

## Timing

A buffer that is not full is flushed once its lifetime has elapsed (its age is at least `OutboundBufferMaxLifetime`), where it used to need to be strictly older. Its age is measured on the monotonic clock of the time provider, so a wall clock that is set back no longer delays a flush.

## Elastic.Transport 2.0

The libraries are built and tested on `Elastic.Transport` 2.0, and need it. `ITransport`, `DistributedTransport` and the response types the libraries use are the ones you know, so code that only hands a transport to a channel compiles unchanged. What changes is below. The [transport layer](../architecture/transport-layer.md) page says more about how a channel is affected.

**An application that references `Elastic.Clients.Elasticsearch` and these libraries needs a client built on transport 2.0.** The response builders of transport 2.0 return `ValueTask` where earlier versions return `Task`. `Elastic.Clients.Elasticsearch` 9.2.1 was built on the earlier ones, and its ES|QL responses throw a `TypeLoadException` (on `EsqlResponseBuilder.BuildAsync`) once the transport is 2.0. The libraries do not use that client.

**A cancelled request comes back as a response.** When the caller cancels, the transport sets `ApiCallDetails.IsCancelled`, marks no node as dead, and the channel gives the batch up and reports it to `ExportExceptionCallback`.

**`RequestTimeout` covers reading the response body.** A node that sends the headers and then stalls ends the request at the timeout, and a connection that breaks while the body is read fails over to the next node. `MaxRetryTimeout`, which bounds the whole call with its retries, defaults to `RequestTimeout`.

**`ConnectionLimit` defaults to no limit.** It was 80. A channel with a high `MaxConcurrency` opens as many connections as it has requests in flight. Set `ConnectionLimit` on the transport configuration to cap it.

**A custom response builder returns `ValueTask`.** If you wrote an `IResponseBuilder` or a `TypedResponseBuilder`, `BuildAsync` returns `ValueTask<TResponse>`. `DynamicResponse` is gone: use `JsonResponse`, which the libraries already use.
