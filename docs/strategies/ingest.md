---
navigation_title: Ingest
---

# Ingest strategies

Ingest strategies control how documents are written to Elasticsearch via the bulk API. They determine the bulk operation header for each document and the target URL.

## IDocumentIngestStrategy&lt;T&gt;

```csharp
public interface IDocumentIngestStrategy<in TDocument>
{
    BulkAction CreateBulkOperationHeader(TDocument document, string channelHash);
    string GetBulkUrl(string defaultPath);
    string RefreshTargets { get; }
}
```

`BulkAction` is a small struct (`Index`, `Create`, `Update`, `Delete`, `ScriptedHashUpsert`, plus `WithRequireAlias` and `WithDynamicTemplates`), so returning one per document does not allocate. The `BulkOperationHeader` classes still work: they convert implicitly to `BulkAction`.

## Built-in strategies

### DataStreamIngestStrategy

Writes `create` operations to a data stream:

```json
{"create": {"_index": "logs-myapp-default"}}
```

### TypeContextIndexIngestStrategy

Resolves the index name, document ID, and routing from `ElasticsearchTypeContext` accessors. Supports date-based index naming and hash-based index rotation.

### WiredStreamIngestStrategy

Writes to wired streams (managed Elasticsearch Streams ingest). Uses `create` operations against `logs/_bulk`, `logs.ecs/_bulk`, or `logs.otel/_bulk` depending on `WiredStreamIngestEndpoint` on the mapping context.
