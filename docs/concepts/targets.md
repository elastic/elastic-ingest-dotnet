---
navigation_title: Targets
---

# Targets

An ingest target controls how documents are written to Elasticsearch via the bulk API: the bulk operation header of each document and the target URL.

## IngestTarget&lt;T&gt;

An `IngestTarget<T>` is immutable data that says where documents go. It makes no network calls and holds no state, so channels can share one.

```csharp
public sealed class IngestTarget<TDocument>
{
    string BulkUrl { get; }
    string RefreshTargets { get; }
    BulkAction CreateBulkOperationHeader(TDocument document, string channelHash, Func<string, string, HashedBulkUpdate>? hashUpdate = null);
}
```

`IngestTo.Index`, `IngestTo.DataStream` and `IngestTo.WiredStream` create one: `IngestTo` says where documents go. `IngestStrategy` (the factory class) then composes a target with a bootstrap plan and the alias and rollover services into the `IIngestStrategy<T>` a channel takes. `IngestStrategy.Context` picks the right one from the `EntityTarget` of the type context. There is no interface to implement: the document id and the content hash come from `[Id]` and `[ContentHash]` on the document type, through the type context.

`BulkAction` is a small struct (`Index`, `Create`, `Update`, `Delete`, `ScriptedHashUpsert`, plus `WithRequireAlias` and `WithDynamicTemplates`), so returning one per document does not allocate. The `BulkOperationHeader` classes still work: they convert implicitly to `BulkAction`.

## Targets

### Data stream

Writes `create` operations to a data stream:

```json
{"create": {}}
```

The URL carries the data stream name (`logs-myapp-default/_bulk`).

### Index

Resolves the index name, document ID and content hash from the `ElasticsearchTypeContext`. A document with an id is indexed, one without is created, and one with a content hash is written with the scripted hash upsert. A fixed index name goes into the URL; a name with a date pattern goes on each operation.

`IngestChannelOptions<T>.HashUpdate` decides what a content hash match does. The sync orchestrators use it to touch the batch date of a document that did not change. Without it a match changes nothing.

### Wired stream

Writes to wired streams (managed Elasticsearch Streams ingest). Uses `create` operations against `logs/_bulk`, `logs.ecs/_bulk`, or `logs.otel/_bulk` depending on `WiredStreamIngestEndpoint` on the mapping context.
