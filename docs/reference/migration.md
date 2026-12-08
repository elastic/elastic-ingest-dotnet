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

## Elastic.Mapping

**The mapping JSON, and so the hash, changes for some types.** The first bootstrap after the upgrade rewrites the templates of the affected types once, and they are stable after that. A field whose type changed (a `byte` that was `byte`, a `byte[]`) needs a new index: a date-rolling index with a write alias gives you that without downtime. [How it deploys](../mapping/how-it-deploys.md#when-the-hash-changes-without-a-change-in-your-code) lists what changes the hash.

- **Field names follow `System.Text.Json`.** A leading acronym is lower-cased the way `JsonNamingPolicy.CamelCase` does: `HTTPStatus` is `httpStatus`, not `hTTPStatus`. Per-property `[JsonPropertyName]` still wins.
- **CLR types map to the field type that holds what the serializer writes.** `byte[]` is `binary`, `byte` is `short` and `sbyte` is `byte`, `ushort` and `uint` are `integer` and `long`, `ulong` is `unsigned_long`, `Half` is `half_float`, `IPAddress` is `ip`, `DateOnly` is `date`, and `TimeSpan`, `TimeOnly`, `char`, `Uri` and `Version` are `keyword`. Dictionaries and framework types such as `JsonElement` are `object` with no sub-fields. The new attributes `[Integer]`, `[Short]`, `[Byte]`, `[Float]`, `[HalfFloat]`, `[ScaledFloat]`, `[UnsignedLong]`, `[DateNanos]` and `[Binary]` set a type explicitly. See [field attributes](../mapping/field-attributes.md).
- **The settings JSON is flat.** `GetIndexJson()` used to nest the `analysis` in a second `settings` object, where Elasticsearch did not read it. Analysis components and index settings are written in ordinal order, so the hash no longer depends on declaration order.
- **A field override of another type replaces the definition.** An override of the same type adds to it. `Merge` also adds the dynamic templates of its source. See [what an override does to a field](../mapping/merge-strategies.md#what-an-override-does-to-a-field).
- **`AnalysisBuilder.Build()` validates.** A component without a parameter Elasticsearch requires (a `keep` filter with no words, an `edge_ngram` with `max_gram` below `min_gram`) throws an `ArgumentException` that names it, where Elasticsearch used to answer `400` when the index was created. A name defined twice on one builder throws the same type, with a message that says which. See [analysis validation](../mapping/analysis.md#validation).
- **`MappingVersionFromAssembly` is gone.** Set `MappingVersion = MappingVersions.FromAssembly` on `[Index<T>]` or `[DataStream<T>]`. There is one setting and no precedence rule.
- **`Shards` and `Replicas` are validated.** `-1` stays the default and leaves the setting out. `Shards = 0` and values below -1 used to be dropped without a word, and are the error `EMAP009` now.
- **The `*Definition` records are internal.** The 56 analysis and 33 field definition records (`CustomAnalyzerDefinition`, `TextFieldDefinition` and so on) are no longer public; the builders (`AnalysisBuilder`, `MappingsBuilder`) are the API, and the interfaces `IAnalyzerDefinition`, `ITokenizerDefinition`, `ITokenFilterDefinition`, `INormalizerDefinition`, `ICharFilterDefinition` and `IFieldDefinition` stay. `RuntimeFieldDefinition` and `DynamicTemplateDefinition` stay public.
- **`ElasticsearchTypeContext` and `TypeFieldMetadata` take fewer constructor parameters.** `ElasticsearchTypeContext` keeps nine required parameters and the other 17 are `init` properties with defaults, so adding one is no longer a break. `TypeFieldMetadata` has three, with `Source` and `TextFields` as `init` properties. `with` expressions work as before. A library compiled against the old constructors needs a rebuild.
- **The generated `IgnoredProperties` and `TextFields` are `IReadOnlyCollection<string>`** (they were `IReadOnlySet<string>`, which `netstandard2.0` does not have). `Contains` still works through LINQ.
- **A context the generator cannot write is an error with a location.** Contexts in the global namespace or nested in partial types, non-public document types, and `[Id]` or `[ContentHash]` on an `int` or `Guid` are generated now. The rest is reported as `EMAP003` to `EMAP009` instead of as compile errors in the generated file, and a project below C# 11 gets `EMAP008`. See [generator diagnostics](../mapping/generator-diagnostics.md).
- **Trimming warns where the reflection fallback is used.** The members of `TypeFieldMetadataResolver` that can reach it carry `RequiresUnreferencedCode` on `net8.0` and later. A type declared in a mapping context never reaches it. See [Native AOT and trimming](../mapping/index.md#native-aot-and-trimming).

## Timing

A buffer that is not full is flushed once its lifetime has elapsed (its age is at least `OutboundBufferMaxLifetime`), where it used to need to be strictly older. Its age is measured on the monotonic clock of the time provider, so a wall clock that is set back no longer delays a flush.

## Elastic.Transport 2.0

The libraries are built and tested on `Elastic.Transport` 2.0, and need it. `ITransport`, `DistributedTransport` and the response types the libraries use are the ones you know, so code that only hands a transport to a channel compiles unchanged. What changes is below. The [transport layer](../architecture/transport-layer.md) page says more about how a channel is affected.

**An application that references `Elastic.Clients.Elasticsearch` and these libraries needs a client built on transport 2.0.** The response builders of transport 2.0 return `ValueTask` where earlier versions return `Task`. `Elastic.Clients.Elasticsearch` 9.2.1 was built on the earlier ones, and its ES|QL responses throw a `TypeLoadException` (on `EsqlResponseBuilder.BuildAsync`) once the transport is 2.0. The libraries do not use that client.

**A cancelled request comes back as a response.** When the caller cancels, the transport sets `ApiCallDetails.IsCancelled`, marks no node as dead, and the channel gives the batch up and reports it to `ExportExceptionCallback`.

**`RequestTimeout` covers reading the response body.** A node that sends the headers and then stalls ends the request at the timeout, and a connection that breaks while the body is read fails over to the next node. `MaxRetryTimeout`, which bounds the whole call with its retries, defaults to `RequestTimeout`.

**`ConnectionLimit` defaults to no limit.** It was 80. A channel with a high `MaxConcurrency` opens as many connections as it has requests in flight. Set `ConnectionLimit` on the transport configuration to cap it.

**A custom response builder returns `ValueTask`.** If you wrote an `IResponseBuilder` or a `TypedResponseBuilder`, `BuildAsync` returns `ValueTask<TResponse>`. `DynamicResponse` is gone: use `JsonResponse`, which the libraries already use.
