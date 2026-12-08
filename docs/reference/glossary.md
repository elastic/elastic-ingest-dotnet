---
navigation_title: Glossary
---

# Glossary

The words the documentation uses, in the order you meet them.

## Writing documents

**Channel**
: A buffer between the code that produces documents and the cluster. It batches documents, sends the batches concurrently, retries, and slows producers down when the cluster is busy. `IngestChannel<T>` writes to Elasticsearch. See [channels](../channels/index.md).

**Batch**, **buffer**
: The documents collected for one `_bulk` request. A batch is sent when it reaches a size, a byte budget or an age. See [buffering and backpressure](../channels/buffering-and-backpressure.md).

**Export**
: One request that sends a batch. `ExportMaxConcurrency` limits how many run at once.

**Backpressure**
: Slowing the producers down, by making a write wait or by dropping it, when the channel cannot send as fast as documents arrive.

**Drain**
: Completing a channel and waiting until every accepted document has reached an end. `WaitForDrainAsync` drains. `Dispose` does not.

**Exhausted**, **rejected**, **dropped**, **abandoned**
: The ways a document can fail to be stored: it used up its retries, the cluster refused it, a full buffer discarded it, or the channel ended before it was done. See [failure handling](../channels/failure-handling.md).

**Callback**
: A delegate on the channel options that is called when something happens, such as an export failing. How a channel reports failures.

## Describing data

**Mapping context**
: A `static partial class` marked `[ElasticsearchMappingContext]` that registers document types with `[Index<T>]`, `[DataStream<T>]` or `[WiredStream<T>]`. The source generator completes it. See [mapping](../mapping/index.md).

**Type context** (`ElasticsearchTypeContext`)
: The generated description of one registration: mappings JSON, settings, hashes, naming and accessors for `[Id]`, `[Timestamp]` and the other marked fields. A channel is built from it.

**Variant**
: A name that tells apart two registrations of the same document type in one context, for example a lexical and a semantic index.

**Content hash**
: A hash of a document's content stored on the document (`[ContentHash]`). A workflow uses it to skip rewriting documents that did not change.

**Mapping hash**, **mapping version**
: The hash of the generated mappings and settings stored on a template, and the optional `MappingVersion` that stops an older deployment from overwriting a newer template. See [version-aware bootstrap guards](../concepts/steps.md#version-aware-bootstrap-guards).

## Where documents go

**Layout**
: The shape of the storage behind a mapping context: a single index, indices that rotate behind an alias, a data stream, or a wired stream. See [choosing a layout](../index-management/choosing-a-layout.md).

**Entity target** (`EntityTarget`)
: Which kind of layout a type context describes: `Index`, `DataStream` or `WiredStream`.

**Write alias**, **read alias**
: The alias documents are written through, and the alias searches go through. A workflow moves them to a new index when a run completes.

**Rollover**
: Creating a new index when the current one is too old, too big or too different. See [rollover](../index-management/rollover/index.md).

**Data stream**, **classic stream**, **wired stream**
: An append-only, time-ordered stream of documents with automatic rollover. Kibana shows one you own as a classic stream. A wired stream is managed by Elasticsearch.

**TSDB**, **LogsDB**
: Modes of a data stream that optimize storage for metrics with dimensions and for logs.

## Doing the work

**Target** (`IngestTarget<T>`)
: Immutable data that says where documents go: the bulk URL, the operation header of each document, the refresh targets. It makes no network call. See [targets](../concepts/targets.md).

**Step** (`IIngestStep`)
: One unit of Elasticsearch-side work: a template, a policy, a drain, a reindex. It says which values it needs and provides, and returns an outcome. See [steps](../concepts/steps.md).

**Step plan** (`StepPlan`)
: An ordered list of steps, checked when it is built, so a step that needs a value nothing provides fails at once.

**Context** (`IngestContext`)
: The typed set of values that steps read and write while a plan runs, such as the transport and the bootstrap inputs.

**Bootstrap**
: Creating the templates, policies and indices a channel needs, as a step plan. `BootstrapMethod` says how failures are handled and `BootstrapTiming` when it runs.

**Workflow**, **run**
: A set of channels with a start plan and a completion plan, run as one unit. `IngestWorkflows.IncrementalSync` and `IngestWorkflows.DeltaSync` create them, and a run is one execution. See [workflows](../concepts/workflows.md).

**Primary**, **secondary**
: The two indices of a workflow. Documents are written to the primary, and the secondary follows it by reindex or by receiving every document.

**Sync mode** (`SyncMode`)
: How a run fills the secondary: `Reindex` (the secondary is good, so only the primary is written and the changes are reindexed) or `Multiplex` (both channels receive every document).

**Incremental sync**, **delta sync**
: The two workflows. A run of an incremental sync sends the whole data set and removes what it did not send. A delta sync sends only changes and never deletes. See [incremental sync](../orchestration/incremental-sync.md) and [delta sync](../orchestration/delta-sync.md).

**Backfill**
: Copying the documents of an old index into the new one a delta run created after a mapping change, before writes are accepted.

**Batch timestamp**
: The time stamped on every document of a run. It decides what a run did not send and names a rolled-over index.

**Interrupted**, **resume**
: A completion that failed after changing the cluster leaves the run interrupted. The next `CompleteAsync` resumes at the first step that did not finish.

## Enrichment

**AI enrichment**, **AI index**
: LLM-generated fields added to indexed documents after the fact, and the index layout that carries them. See [AI enrichment](../ai-enrichment.md).
