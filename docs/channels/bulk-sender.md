---
navigation_title: Bulk sender and pull ingestion
---

# Bulk sender and pull ingestion

Channels are a *push* model: you write events, the channel owns the threads, batching, concurrency and retry. Two other shapes are common:

| You have | Use |
|----------|-----|
| One batch you built yourself, and your own retry/ordering/threading | [`BulkSender`](#bulksender): one request per call, no threads, nothing to dispose |
| A finite list or `IAsyncEnumerable` you want stored | [`IngestAllAsync`](#ingestallasync): pulls, batches, sends and returns when everything settled |
| A configured channel (strategies, bootstrap, callbacks) and a finite sequence | [`channel.IngestAllAsync`](#pulling-through-a-channel) |

A bounded source does not need the push machinery. A pull run reads the source itself (so it never outruns the exporters), starts no loops or flush timer of its own, takes a token and returns a result. Both pull calls share one loop, a bounded number of batches in flight, and the channel's shared export gate, see [the exporter](../architecture/exporter.md).

Measured over local HTTP (`benchmarks/Elastic.Ingest.Elasticsearch.HttpBenchmarks -- --pull`, 200,000 documents of 1,000 per request, one machine with 18 cores, a server that answers at once, so this is the client's own cost): pushing through a channel, pulling through the same channel and pulling through a `BulkSender` all delivered every document and ran at about 1.0M, 1.0M and 1.7M documents per second at 4 requests in flight (the sender to 4.7M at 16). With a server that takes 50 ms per request all three are limited by it alike (about 70,000 per second at 4 in flight, 260,000 at 16). The pull arms keep no threads of their own after the run, the push arm keeps its two loops. Treat the numbers as a comparison of the three on one machine, not as a promise.

None of these require `Elastic.Mapping`, an `[Index<T>]` attribute or a bootstrap step. All of them work with a plain `ITransport` and a `JsonTypeInfo<T>`, so they are AOT and trim safe when you use a source generated serializer context.

## BulkSender

A `BulkSender<TItem, TBody>` is immutable and thread safe. Per call it serializes into a pooled buffer, sends one `_bulk` request, and returns the typed `BulkResponse`.

```csharp
var sender = BulkSender.Create(transport, MyContext.Default.Product,
    action: static p => BulkAction.Index(id: p.Sku), target: "products");

BulkResponse response = await sender.SendAsync(products, ct);   // POST products/_bulk
if (!response.AllItemsPersisted()) { /* inspect response.Items */ }
```

`SendAsync` accepts a `ReadOnlySpan<TItem>` (arrays, `CollectionsMarshal.AsSpan(list)`, slices) or an `IEnumerable<TItem>`.

### Controlling the action per item

The `Action` delegate runs once per item and returns a `BulkAction`. It is a small struct, so this does not allocate.

| `BulkAction` | Written as |
|--------------|------------|
| `Index(id?, index?)` | `{"index":{...}}` + document |
| `Create(id?, index?)` | `{"create":{...}}` + document (409 if the id exists) |
| `Update(id, index?)` | `{"update":{...}}` + `{"doc_as_upsert":true,"doc":...}` |
| `Delete(id, index?)` | `{"delete":{...}}` only, no body line |
| `ScriptedHashUpsert(id, HashedBulkUpdate, index?)` | scripted upsert that only replaces the document when its hash changed |

`.WithRequireAlias()` and `.WithDynamicTemplates(...)` modify an action, and so do the per action fields below. When `index` is `null` the sender's `Target` applies (`{target}/_bulk`); when both are `null` the request goes to `_bulk` and the action must carry the index.

#### Fields of an action

Each of these returns a copy of the action. Elasticsearch accepts different fields per operation, so a field that an operation does not take throws `InvalidOperationException` when you set it, rather than being left out of the request silently.

| Method | Written as | Index | Create | Update | Delete |
|--------|------------|:-----:|:------:|:------:|:------:|
| `WithRouting(routing)` | `routing` | yes | yes | yes | yes |
| `WithPipeline(pipeline)` | `pipeline`, instead of the pipeline of the request (`"_none"` turns the default off) | yes | yes | yes | no |
| `WithVersion(version, type)` | `version` and `version_type`: write only if the stored version compares well (`External` by default, or `ExternalGte`, or `Internal`) | yes | yes | no | yes |
| `WithIfSeqNo(seqNo, primaryTerm)` | `if_seq_no` and `if_primary_term`: write only if the document was not changed since | yes | yes | yes | yes |
| `WithRetryOnConflict(n)` | `retry_on_conflict` | no | no | yes | no |
| `WithRequireDataStream()` | `require_data_stream` | yes | yes | no | no |
| `WithDynamicTemplateParams(...)` | `dynamic_template_params`, per field | yes | yes | no | no |
| `WithoutUpsert()` | leaves `doc_as_upsert` out of the update, so a missing document fails with a 404 | no | no | yes | no |
| `WithDetectNoop(bool)` | `detect_noop` on the update document, which Elasticsearch sets to `true` unless told | no | no | yes | no |

`WithVersion` for an update is refused because Elasticsearch refuses it: use `WithIfSeqNo`. The sequence number and primary term come from an earlier response, see [What the write did](#what-the-write-did). The `BulkOperationHeader` classes have the same properties, and write the same line.

`TItem` and `TBody` are separate so the action can be derived from a change record while the body is just the payload:

```csharp
var sender = new BulkSender<ChangeRecord, JsonElement>(new()
{
    Transport    = transport,
    BodyTypeInfo = MyContext.Default.JsonElement,
    Body         = static c => c.After,              // not called for deletes
    Action       = static c => c.Op switch
    {
        Op.Insert => BulkAction.Index(c.Key, c.IndexName),
        Op.Update => BulkAction.Update(c.Key, c.IndexName),
        Op.Delete => BulkAction.Delete(c.Key, c.IndexName),
        _ => throw new ArgumentOutOfRangeException()
    },
    Retry = BulkRetryPolicy.None                     // the caller owns retry
});
```

### Retry is opt-in

The default is `BulkRetryPolicy.None`: exactly one request. `BulkRetryPolicy.Default` retries items that failed with 429, 502, 503 or 504 up to three times, backing off 2, 4 and 6 seconds (the same as a channel's `ExportBackoffPeriod`). Everything is replaceable:

```csharp
Retry = BulkRetryPolicy.Default with
{
    MaxRetries  = 5,
    Backoff     = static n => TimeSpan.FromMilliseconds(100 * (1 << n)),
    IsRetryable = static item => item.Status is 429 or 503
}
```

Only the failed items are re-sent, without serializing them again. **`response.Items` always lines up position by position with the items you passed in**, also after retries: each position holds the last result for that item, so `response.Items[i]` belongs to `items[i]`. A top level HTTP 429 or 503 re-sends the whole request (`RetryAllOnHttp429`); any other top level error ends the sending.

### Refresh and timeout

Two options apply to every request a sender sends, including retries and the batches of `IngestAllAsync`:

```csharp
var sender = BulkSender.Create(transport, MyContext.Default.Order,
    action: static o => BulkAction.Index(id: o.Id),
    target: "orders",
    refresh: BulkRefresh.WaitFor,                       // POST orders/_bulk?refresh=wait_for&filter_path=...
    requestTimeout: TimeSpan.FromSeconds(30));
```

| Option | Effect |
|--------|--------|
| `Refresh` | Sets the `refresh` parameter: `BulkRefresh.WaitFor` returns once the documents are visible to search without forcing a refresh, `True` refreshes the affected shards before returning, `False` sends `refresh=false`. `null` (the default) sends nothing and Elasticsearch refreshes on the index's own interval. |
| `RequestTimeout` | The client side timeout of each `_bulk` request, layered on top of the transport's own configuration. `null` (the default) leaves the transport's timeout in place. It must be positive or `Timeout.InfiniteTimeSpan`. |

`RequestTimeout` is the client's wait for the HTTP response. It is not Elasticsearch's server side `timeout` parameter, which limits how long the cluster waits for active shards or mapping updates.

Both are fixed for the lifetime of a sender. To vary them per call, keep one sender per setting. A sender is cheap, immutable and thread safe. There is deliberately no free form query string, so these options cannot collide with the built in `filter_path`.

### Request parameters

Three more options set a query parameter of every `_bulk` request. All three are off by default: when none is set the URL is exactly the one shown above, and the same properties exist on the channel options.

| Option | Parameter sent | Effect |
|--------|----------------|--------|
| `Pipeline` | `pipeline=<id>` | Runs every document through that ingest pipeline. `"_none"` turns the index's default pipeline off for the request. `null` (the default) sends nothing. An empty or whitespace id throws `ArgumentException`. |
| `RequireDataStream` | `require_data_stream=true` | Fails an action that would create a plain index because no data stream template matches, instead of creating it. `false` (the default) sends nothing. |
| `IncludeSourceOnError` | `include_source_on_error=true` or `false` | Whether Elasticsearch puts a part of the document in the error of an item it could not parse. `null` (the default) sends nothing and the server decides (it includes the source by default). **The source can hold sensitive data**: the error reaches `BulkResponseItem.Error`, your callbacks and your logs. |

Four more are set the same way, and also off by default:

| Option | Parameter sent | Effect |
|--------|----------------|--------|
| `ServerTimeout` | `timeout=<n>ms` | How long Elasticsearch waits for the active shards and for mapping updates. Not the client side `RequestTimeout`: keep that one longer. At least a millisecond, or `ArgumentOutOfRangeException`. |
| `WaitForActiveShards` | `wait_for_active_shards=<value>` | `"all"` or a number of shard copies, for example `"2"`. Anything else throws `ArgumentException`. |
| `Routing` | `routing=<value>` | The routing of every action that sets none with `WithRouting`. An empty value throws `ArgumentException`. |
| `RequireAlias` | `require_alias=true` | Fails an action whose index is not an existing alias. `WithRequireAlias()` asks for single actions. |

The parameters follow `filter_path` in this order: `pipeline`, `require_data_stream`, `include_source_on_error`, `list_executed_pipelines`, `timeout`, `wait_for_active_shards`, `routing`, `require_alias`. The pipeline id and the routing are escaped, so any text is sent as that text. `RequireDataStream` makes no sense for a channel that writes to a plain index, and Elasticsearch rejects every document of such a request.

### Generated ids and resolved indices

`BulkResponseItem.Id` and `BulkResponseItem.Index` report the `_id` and `_index` Elasticsearch used for each item. They are the only way to learn an id the server generated (`BulkAction.Index()` or `Create()` without an id) or the concrete index behind an alias (`WithRequireAlias()`) or a data stream. Neither is reported by default; ask for the fields you use with `ReturnItemIdentity`:

```csharp
var sender = new BulkSender<Event, Event>(new BulkSenderOptions<Event, Event>
{
    /* transport, action, body ... */
    ReturnItemIdentity = Track.Id                         // or Track.Index, or Track.Id | Track.Index
});

BulkResponse response = await sender.SendAsync(events, ct);
var generatedId = response.Items.First().Id;              // "AXx9kQ3pTzGm..." assigned by Elasticsearch
```

`BulkSender.Create(..., itemIdentity: Track.Id | Track.Index)` takes the same flags, and the channel options have the same `ReturnItemIdentity` property.

| Flag | Reports | Use it for |
|------|---------|-----------|
| `Track.Id` | `Id`: the generated id, or the explicit id echoed back | learning ids Elasticsearch assigned |
| `Track.Index` | `Index`: the concrete index that received the item | learning the backing index behind an alias or data stream |
| `Track.FailureStore` | `FailureStore`: what happened to the item with respect to the data stream's failure store | telling a document that was kept in the failure store from one that was lost |
| `Track.Outcome` | `Result`, `Version`, `SeqNo`, `PrimaryTerm`: what the write did and the numbers to guard the next one with | optimistic concurrency, see [What the write did](#what-the-write-did) |
| `Track.ExecutedPipelines` | `ExecutedPipelines`: the ingest pipelines that ran for the item, in order | checking that a default or final pipeline ran, see [Which pipelines ran](#which-pipelines-ran) |

`FailureStore` is a `BulkFailureStoreStatus`. Elasticsearch only reports it when it has something to say, so `NotReported` means the server said nothing: `Track.FailureStore` was not requested, or the item has no failure store status. `Used` means the document was rejected from the data stream and stored in its failure store. `Failed` means it was rejected from the failure store too, and is lost. `NotEnabled` means it was rejected and the data stream has no failure store. `Unknown` is a value this library does not know.

Each field costs something, so request only what you use. A response item that only carries an action and a status is a shared, immutable instance and allocates nothing. An item that carries an `_id` is its own object (about 56 bytes) plus the id string (about 64 bytes), and the response is larger because every item repeats the field. The index string is reused across the items of a response, so `Track.Index` costs about half of `Track.Id`. Measured for 1,000 items: 18 KB without either field, 74 KB with `Track.Index`, 138 KB with `Track.Id` or both. Many workloads, for example logs written to a data stream, need neither and pay nothing.

The flags apply to every request the sender issues, retries and the batches of `IngestAllAsync` included. `response.Items[i]` still belongs to `items[i]`, carrying the identity from the attempt that settled it, and `IngestAllAsync` failures expose the same properties. A request that failed as a whole has no items, so the failures made up for it have `Id` and `Index` set to `null`.

Channels work the same way: set `ReturnItemIdentity = Track.Id | Track.Index` on the channel options to have `DirectWriteAsync`, the response callbacks and `IngestAllAsync` see `Id` and `Index` for every item.

### Which pipelines ran

`BulkResponseItem.ExecutedPipelines` lists the ingest pipelines that ran for an item, in the order they ran: the request `pipeline`, the index's default pipeline, and a final pipeline. It is `null` when the response did not list them, and Elasticsearch leaves the field out when no pipeline ran. Two things have to happen for it to be filled: Elasticsearch has to be asked to list them, and the response has to be allowed to carry the field.

```csharp
// every index and create item
ListExecutedPipelines = true,
ReturnItemIdentity = Track.ExecutedPipelines

// or only the documents you want to check: ask on their action
Action = e => e.IsAudited ? BulkAction.Index(e.Id).WithListExecutedPipelines() : BulkAction.Index(e.Id),
ReturnItemIdentity = Track.ExecutedPipelines
```

`Track.ExecutedPipelines` lets the response carry the field. `ListExecutedPipelines = true` (on the sender options and on the channel options) asks Elasticsearch to list the pipelines for every `index` and `create` item, and `WithListExecutedPipelines()` asks for single documents. Without `Track.ExecutedPipelines` the field is asked for but filtered out of the response, and without a request to list them the field stays `null`. The action flag is written for `index` and `create` only: Elasticsearch accepts it on an `update` and a `delete` but lists nothing for them, so the library does not write it there. A `BulkOperationHeader` has the same `ListExecutedPipelines` property.


### What the write did

`Track.Outcome` adds `_seq_no` and `_primary_term` to the `filter_path`, and reads them together with `_version` and `result`, which the default response already has. `Result` is `created`, `updated`, `deleted`, `not_found` or `noop` (an update that changed nothing). Take `SeqNo` and `PrimaryTerm` from the response to write the next version of a document only if nobody changed it in between:

```csharp
var response = await sender.SendAsync(items);            // ReturnItemIdentity = Track.Outcome
var item = response.Items[0];
// later
var action = BulkAction.Index(id).WithIfSeqNo(item.SeqNo!.Value, item.PrimaryTerm!.Value);   // 409 if the document changed
```

The four properties are `null` for an item of a request that did not ask for the outcome, so those items stay shared instances that allocate nothing.

### Serialization settings

By default a sender serializes documents the same way channels do: with `DefaultIgnoreCondition = WhenWritingDefault` (members holding their default value, such as `int N = 0` or a `null` string, are omitted). Output from `BulkSender` and from a channel is therefore identical for the same document.

This default is applied on top of your `JsonTypeInfo`: it **overrides a `DefaultIgnoreCondition` set on your serializer context** (via `[JsonSourceGenerationOptions]`), exactly as it does for channels. Per property attributes such as `[JsonIgnore(Condition = ...)]`, custom converters and naming policies keep working. To serialize exactly as your type info is configured, set `ApplyLibrarySerializerDefaults = false` on `BulkSenderOptions`.

## IngestAllAsync

For "I have a list, store it":

```csharp
BulkIngestAllResult result = await BulkSender.IngestAllAsync(
    transport, MyContext.Default.Product, products, target: "products");

if (result.Failures.Count > 0)
    foreach (var f in result.Failures)
        Console.WriteLine($"{f.Position}: {f.Item.Status} {f.Item.Error?.Reason}");
```

It batches the source (`BatchSize`, default 1,000), sends up to `MaxConcurrency` requests at a time (default: 128, the same ceiling as a channel; `1` keeps strict order), retries with `BulkRetryPolicy.Default` unless `IngestAllOptions.Retry` says otherwise, and returns when every batch settled. `Failures` are the items that were still failing after retries, with their position in the source, up to `MaxRecordedFailures` (default 1,000, the first to settle); `Failed` counts all of them and `FailuresTruncated` says there were more. For a large source take failures as they happen with `OnRejected` (called per batch, one call at a time) instead of keeping them, and follow the run with `OnProgress` (read, batches, settled, failed so far). A channel's `IngestAllAsync` has the same progress callback; its rejected items go to `ServerRejectionCallback` as for pushed events. Arrays are sliced without copying; lists and other sequences are copied into pooled arrays. There is an `IAsyncEnumerable<T>` overload, and the same methods exist as instance methods on a configured `BulkSender`.

To follow a run as it goes, `IngestAllStreamAsync` on a configured sender (or on a channel) yields an update after every settled batch, the last one being the end state:

```csharp
await foreach (var update in sender.IngestAllStreamAsync(docs, new IngestAllOptions { MaxConcurrency = 16 }))
{
    Console.WriteLine($"{update.Progress.Succeeded} stored, {update.Progress.Failed} failed");
    foreach (var failure in update.Failures)
        Console.WriteLine($"position {failure.Position}: {failure.Item.Status}");
}
```

Breaking out of the loop cancels the run. `IngestAllAsync` is the call to make when only the result matters.

## Pulling through a channel

When you want a channel's strategies, bootstrap and callbacks but already hold a finite sequence:

```csharp
IngestAllResult result = await channel.IngestAllAsync(products, maxConcurrency: 1, ctx);
```

The channel fills batches of `BatchExportSize` straight from the source and exports them with the same retry and callback machinery used for pushed events. It bypasses the inbound buffer: no threads are started by the call (the channel's own loops run as for any channel), `InflightEvents` is untouched, the channel is not completed, and the task completes exactly when every batch settled, so no `WaitForDrainAsync` is needed. The channel stays usable: call `IngestAllAsync` repeatedly, or mix it with `TryWrite`.

- `maxConcurrency` defaults to the channel's `MaxConcurrency`; `1` preserves order.
- For `IAsyncEnumerable` sources a partial batch older than `OutboundBufferMaxLifetime` is exported even while the source is stalled.
- `IngestAllResult.RetriesExhausted` counts items that were still failing when `ExportMaxRetries` ran out. Permanently rejected items are reported through `ServerRejectionCallback` as for pushed events.
- This works for a channel built from plain `IndexChannelOptions<T>` (an `IndexFormat` and a transport) as well as for the `[Index<T>]` mapping context path.
