---
navigation_title: Troubleshooting
---

# Troubleshooting

Start with the callbacks: a channel reports every failure through them and throws almost nothing at the call that wrote the document. If you have not set `ExportExceptionCallback`, `ExportMaxRetriesCallback`, `ServerRejectionCallback` and `ItemsAbandonedCallback` yet, set them first. See [failure handling](../channels/failure-handling.md).

## Documents are missing

Work through these in order.

1. **Did the write return `false`?** `TryWrite` and `WaitToWriteAsync` return `false`, without throwing, after the channel was completed (`WaitForDrainAsync` completes it) or disposed, and when a full buffer in `Wait` mode refuses a `TryWrite`. Check the return value.
2. **Did the buffer drop it?** With `BoundedChannelFullMode.DropWrite` the write reports success and `BufferItemDropped` gets the document. Count it there.
3. **Did you drain before you disposed?** `Dispose` is not a flush. Documents still buffered are lost, and `ItemsAbandonedCallback` says how many. Always `await channel.WaitForDrainAsync(...)` first, and read its result.
4. **Did the cluster reject it?** `ServerRejectionCallback` gets each document with its response item: the status and the error reason (a mapping conflict is a 400). `ExportMaxRetriesCallback` gets the documents that used up their retries.
5. **Is it there, but not searchable?** A refresh makes documents visible. The workflows refresh in `CompleteAsync`; a plain channel does not, so call `channel.RefreshAsync()` or wait for the refresh interval.
6. **Is the search going to the right place?** A search goes to the read alias, which moves only when a workflow completes. Documents written during a run are not visible through the alias until `CompleteAsync` has swapped it.

## A bootstrap fails

A channel bootstraps itself before its first export, and `BootstrapElasticsearchAsync(BootstrapMethod.Failure)` does it at startup. A failing step is thrown, with the response in the message; a failure of the first export rejects the documents of that export, through the callbacks, and the next export tries again. `Silent` ignores the failure and continues, and `BootstrapMethod.None` never bootstraps. Typical causes:

- **A 401 or 403:** the credentials may write documents but not templates. Bootstrap needs to manage templates (and ILM policies or inference endpoints if you use those steps). The message says so and names `BootstrapMethod.None`: either bootstrap with an account that can and write with a narrower one that has `BootstrapMethod.None`, or manage the templates elsewhere.
- **ILM on serverless:** the ILM step is skipped on a serverless cluster, and component templates do not attach the policy there. Use [data stream lifecycle](../index-management/ilm-and-lifecycle.md).
- **A template that never changes:** the template step skips the PUT when the stored hash equals the new one. That is the point. A stale mapping with an unchanged hash means the mapping in your code did not change.
- **Mapping conflicts:** the index already has a field with another type than your mapping wants. A mapping can only be extended in place, so a field of a different type cannot be changed. `channel.MappingConflicts` lists the fields after a bootstrap. In a sync workflow the run creates a new index; for a single index, reindex into a new one.

## An older version of the application overwrites newer templates

During a rolling deployment, a pod that still runs the previous version bootstraps with the previous mapping and replaces the templates of the new version. Set `MappingVersion` on the index or data stream attribute: the version is stored in `_meta.mapping_version`, and a pod whose version is older than the stored one skips the bootstrap instead of downgrading. See [version-aware bootstrap guards](../concepts/steps.md#version-aware-bootstrap-guards).

## A new index appears after an upgrade

The bootstrap compares a hash of the generated mappings and settings with the one stored on the template. A change to your document type, to the analysis, or to the generated JSON itself (a newer `Elastic.Mapping` can write a field type or an ordering differently) changes the hash. The next bootstrap rewrites the templates once, and a workflow that works with aliases creates a new, date-stamped index and fills it (incremental sync) or backfills it from the old one (delta sync). Afterwards the hash is stable again. `OnRolloverDecision` on a workflow tells you what was decided and why.

## 429 and retries

A `429` means the cluster rejected the work because its write queue is full. The channel retries it, backs off, and with [adaptive concurrency](../architecture/adaptive-concurrency.md) runs fewer exports at once until the pushback stops. Persistent 429s are a cluster capacity problem: more write capacity, smaller `ExportMaxConcurrency` or `OutboundBufferMaxSize`, or less traffic. Watch `exports.target` and `items.retried` in the [metrics](../channels/metrics.md). A document that is still 429 after `ExportMaxRetries` retries (default 3) ends up in `ExportMaxRetriesCallback`.

## The channel is slow to stop

- `WaitForDrainAsync` without a `maxWait` waits for an estimate that includes the backoff of retries. Pass a `maxWait` you can live with and check the `bool` it returns.
- `Dispose` waits up to one backoff period (4 seconds by default) for running exports, on the calling thread. Do not dispose from a context that must not block, and drain first.
- A slow export keeps its slot for the whole request. Check `export.duration`, the request timeout of the transport, and the cluster.

## A workflow's `CompleteAsync` does not return `true`

| Result | Meaning | What to do |
|--------|---------|------------|
| Returns `false` | A channel did not drain within `drainMaxWait`. Nothing changed | Call it again, with a longer `drainMaxWait` if the data set is large |
| Throws on the second call after success | A completed run is final | Create a new run for the next batch of documents |
| Throws a task failure | A reindex or delete-by-query ended with failures, or a refresh or alias switch was refused | Read the message. The run is `Interrupted`: writes are refused and the next `CompleteAsync` resumes at the first unfinished step |
| `TryWrite` throws about a backfill | A delta run created a new index that must be filled first | Enumerate `BackfillRolledOverIndicesAsync()`, or add `IngestSteps.BackfillRolledOver` to `PrepareSteps`. See [delta sync](../orchestration/delta-sync.md#when-the-mapping-changes) |

## The project does not compile after adding a mapping context

The source generator reports a problem as an error with an id: `EMAP001` to `EMAP009` or `ELASTIC001`. [Generator diagnostics](../mapping/generator-diagnostics.md) lists each one with its fix. The most common are `EMAP003` (the context is not `partial`) and `EMAP008` (the project is below C# 11).

## Still stuck

Print the channel (`Console.WriteLine(channel)`) for its counters, look at the [metrics](../channels/metrics.md), and reproduce with a scripted transport that answers what you saw. See [testing your ingest code](testing.md). If it looks like a defect, open an issue on the repository with the callback output and the library version.
