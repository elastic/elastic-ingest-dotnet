---
navigation_title: Field attributes
---

# Field attributes

Field attributes on your document class properties control which Elasticsearch field type the source generator emits. When no attribute is present, the generator infers a type from CLR conventions.

## Default type inference

When no attribute is present, the generator picks the field type that holds what `System.Text.Json` writes for the CLR type. A nullable value type maps like its underlying type, and a collection or array maps like its element type, because Elasticsearch does not tell one value from an array of them.

| CLR type | Default field type |
|----------|--------------------|
| `string` | `text` with a `.keyword` sub-field (`ignore_above` 256) |
| `int` | `integer` |
| `long` | `long` |
| `short` | `short` |
| `sbyte` | `byte` |
| `byte` | `short` (a .NET `byte` is 0 to 255 and an Elasticsearch `byte` is -128 to 127) |
| `ushort` | `integer` |
| `uint` | `long` |
| `ulong` | `unsigned_long` |
| `float` | `float` |
| `double`, `decimal` | `double` |
| `Half` | `half_float` |
| `bool` | `boolean` |
| `DateTime`, `DateTimeOffset`, `DateOnly` | `date` |
| `Guid`, `char`, `TimeSpan`, `TimeOnly`, `Uri`, `Version` | `keyword` |
| `IPAddress` | `ip` |
| `byte[]`, `Memory<byte>`, `ReadOnlyMemory<byte>` | `binary` (written as one base64 string) |
| Enum types | `keyword` |
| `Dictionary<,>`, `IDictionary<,>`, `IReadOnlyDictionary<,>` | `object`, with no sub-fields |
| `JsonElement`, `JsonNode` and other types in a `System.*` namespace | `object`, with no sub-fields |
| Your own classes | `object`, with one sub-field per property (recursively) |
| `IEnumerable<T>`, `List<T>`, `T[]` | the field type of `T` |

:::{note}
A dictionary and a framework type get no sub-fields because their CLR properties (`Count`, `Keys`, `AddressFamily`, `TotalDays`) are not what the serializer writes. Use [`[Flattened]`](#complex-types) for free-form metadata, or `AddProperty` in `ConfigureMappings` to name the keys you know.
:::

`decimal` maps to `double`, so a `decimal` loses precision in the index. Use `[ScaledFloat]` for a price or other fixed-point amount.

Use explicit attributes to override the default or set field-specific options.

## Text and keyword fields

```csharp
public class Article
{
    [Text(Analyzer = "english", SearchAnalyzer = "english")]
    public string Body { get; set; }

    [Keyword(Normalizer = "lowercase", IgnoreAbove = 256)]
    public string Category { get; set; }

    [Completion(Analyzer = "simple")]
    public string Suggest { get; set; }
}
```

:::{dropdown} [Text] options
| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Analyzer` | `string?` | `null` | Analyzer used at index time |
| `SearchAnalyzer` | `string?` | `null` | Analyzer used at search time (falls back to `Analyzer`) |
| `Norms` | `bool` | `true` | Store field length norms for relevance scoring |
| `Index` | `bool` | `true` | Whether the field is searchable |

When no `[Text]` or `[Keyword]` attribute is present on a `string` property, the generator defaults to `text` with an automatic `.keyword` sub-field. Use `[Text]` explicitly when you need to set analyzer options.
:::

:::{dropdown} [Keyword] options
| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Normalizer` | `string?` | `null` | Normalizer for case-insensitive matching |
| `IgnoreAbove` | `int` | `0` (no limit) | Values longer than this are not indexed (still stored) |
| `DocValues` | `bool` | `true` | Store doc values for sorting and aggregations |
| `Index` | `bool` | `true` | Whether the field is searchable |
:::

:::{dropdown} [Completion] options
| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Analyzer` | `string?` | `null` | Analyzer for indexing |
| `SearchAnalyzer` | `string?` | `null` | Analyzer for search |
:::

## Numeric, date, and boolean fields

```csharp
public class Order
{
    [Integer]
    public int Quantity { get; set; }

    [Long]
    public long Sequence { get; set; }

    [ScaledFloat(ScalingFactor = 100)]
    public decimal Price { get; set; }

    [Date(Format = "strict_date_optional_time||epoch_millis")]
    public DateTimeOffset CreatedAt { get; set; }

    [Boolean]
    public bool IsActive { get; set; }

    [Binary]
    public byte[] Thumbnail { get; set; }
}
```

| Attribute | Field type | Typical CLR type |
|-----------|------------|------------------|
| `[Byte]` | `byte` | `sbyte` |
| `[Short]` | `short` | `short`, `byte` |
| `[Integer]` | `integer` | `int`, `ushort` |
| `[Long]` | `long` | `long`, `uint` |
| `[UnsignedLong]` | `unsigned_long` | `ulong` |
| `[HalfFloat]` | `half_float` | `Half` |
| `[Float]` | `float` | `float` |
| `[Double]` | `double` | `double`, `decimal` |
| `[ScaledFloat]` | `scaled_float` | `decimal`, `double` |
| `[Date]` | `date` | `DateTime`, `DateTimeOffset`, `DateOnly` |
| `[DateNanos]` | `date_nanos` | `DateTime`, `DateTimeOffset` |
| `[Boolean]` | `boolean` | `bool` |
| `[Binary]` | `binary` | `byte[]` |

An attribute decides the field type, whatever the CLR type is. It does not change how the value is serialized: `[Short]` on an `int` property maps a `short` field, and a value that does not fit is rejected by Elasticsearch.

:::{dropdown} Options for numeric, date, and boolean fields
`[Byte]`, `[Short]`, `[Integer]`, `[Long]`, `[UnsignedLong]`, `[HalfFloat]`, `[Float]`, `[Double]`, `[ScaledFloat]`, `[Date]`, `[DateNanos]` and `[Boolean]` all support:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `DocValues` | `bool` | `true` | Store doc values for sorting and aggregations |
| `Index` | `bool` | `true` | Whether the field is searchable |

`[Date]` and `[DateNanos]` additionally support:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Format` | `string?` | `null` | Date format string |

`[ScaledFloat]` additionally supports:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `ScalingFactor` | `double` | `100` | Multiplier the value is scaled by before it is stored as a `long`. Elasticsearch has no default for it, so it is always written. `100` keeps two decimals |

`[Binary]` has its own options, because a `binary` field is neither indexed nor searchable:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `DocValues` | `bool` | `false` | Store doc values |
| `Store` | `bool` | `false` | Store the field outside `_source` |
:::

## Geo and network fields

```csharp
public class Store
{
    [GeoPoint]
    public GeoLocation Location { get; set; }

    [GeoShape]
    public object DeliveryZone { get; set; }

    [Ip]
    public string ClientIp { get; set; }
}
```

These attributes have no additional options.

## Vector and semantic fields

```csharp
public class Document
{
    [DenseVector(Dims = 384, Similarity = "cosine")]
    public float[] Embedding { get; set; }

    [SemanticText(InferenceId = "my-elser-endpoint")]
    public string Content { get; set; }
}
```

:::{dropdown} [DenseVector] and [SemanticText] options
**[DenseVector]**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Dims` | `int` | none: **required** | Number of dimensions. The attribute does not compile without it |
| `Similarity` | `string?` | `null` | Similarity function (`cosine`, `dot_product`, `l2_norm`) |

**[SemanticText]**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `InferenceId` | `string?` | `null` | Inference endpoint ID |
:::

## Complex types

```csharp
public class Order
{
    [Object]
    public Address ShippingAddress { get; set; }

    [Nested(IncludeInParent = true)]
    public List<LineItem> Items { get; set; }

    [Flattened]
    public Dictionary<string, object?> Metadata { get; set; }
}
```

`[Flattened]` indexes the whole object, with any keys, as a single `flattened` field whose leaf values are keywords. It suits free-form metadata. It has no options.

:::{dropdown} [Object] and [Nested] options
**[Object]**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Enabled` | `bool` | `true` | When `false`, the object is stored but not indexed |

**[Nested]**

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `IncludeInParent` | `bool` | `false` | Include nested documents in the parent document |
| `IncludeInRoot` | `bool` | `false` | Include nested documents in the root document |

Use `[Nested]` when you need to query array elements independently (e.g. "find orders where item.name = X AND item.price < Y" without cross-matching).
:::

## Ingest metadata attributes

:::{note}
These attributes do not produce Elasticsearch field type mappings. They tell the source generator to produce accessor delegates that the ingest channel uses at runtime for bulk operations, index naming, and deduplication.
:::

| Attribute | Purpose | Effect on ingest |
|-----------|---------|-----------------|
| `[Id]` | Marks the document `_id` field | Bulk operations use `index` (upsert) instead of `create` |
| `[Timestamp]` | Marks the timestamp field | Required for data streams; used for date-based index naming |
| `[ContentHash]` | Marks a content hash field | Enables hash-based index reuse (skip recreating unchanged indices) |
| `[BatchIndexDate]` | Auto-stamped batch date | All documents in a batch share one timestamp for index naming |
| `[LastUpdated]` | Auto-stamped current time | Each document gets the write time |

```csharp
public class Product
{
    [Id]
    [Keyword]
    public string Sku { get; set; }

    [Timestamp]
    public DateTimeOffset CreatedAt { get; set; }

    [ContentHash]
    [Keyword]
    public string Hash { get; set; }

    [BatchIndexDate]
    public DateTimeOffset IndexedAt { get; set; }

    [LastUpdated]
    public DateTimeOffset UpdatedAt { get; set; }
}
```

## AI enrichment attributes

:::{note}
These attributes mark fields for the AI enrichment pipeline. They do not affect Elasticsearch field type mappings.
:::

| Attribute | Purpose |
|-----------|---------|
| `[AiInput]` | Field content is sent to the LLM as input |
| `[AiField]` | Field is populated by LLM output |

## TSDB dimensions

Use `[Dimension]` on keyword fields when `DataStreamMode = DataStreamMode.Tsdb`:

```csharp
public class Metric
{
    [Dimension]
    [Keyword]
    public string Host { get; set; }

    [Dimension]
    [Keyword]
    public string Service { get; set; }

    [Long]
    public long CpuPercent { get; set; }
}
```

## Combining attributes

Field attributes can be combined with ingest metadata attributes on the same property:

```csharp
public class Product
{
    [Id]           // Ingest: use as _id
    [Keyword]      // Mapping: keyword field type
    public string Sku { get; set; }

    [Timestamp]    // Ingest: use for date-pattern naming
    [Date]         // Mapping: date field type
    public DateTimeOffset CreatedAt { get; set; }
}
```
