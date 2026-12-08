---
navigation_title: Mapping
---

# Elastic.Mapping

Describe your Elasticsearch mapping with C# attributes. A source generator turns those declarations into component template JSON at compile time, so you never write mapping JSON by hand.

```csharp
public class Product
{
    [Id]
    [Keyword]
    public string Sku { get; set; }

    [Text(Analyzer = "standard")]
    public string Name { get; set; }

    [Keyword]
    public string Category { get; set; }
}

[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
public static partial class MyContext;
```

From this declaration, the source generator produces all the JSON, hashes, and metadata that `Elastic.Ingest.Elasticsearch` needs to create templates, send bulk requests, and manage indices.

## Install

```shell
dotnet add package Elastic.Ingest.Elasticsearch
```

This pulls in `Elastic.Mapping` (with the bundled source generator) and `Elastic.Channels` as transitive dependencies.

## What happens at compile time

```mermaid
flowchart LR
    A["Document class\n+ field attributes"] --> B["Source generator"]
    C["Context class\n+ Index, DataStream"] --> B
    D["ConfigureAnalysis\nConfigureMappings"] --> B
    B --> E["Mappings JSON"]
    B --> F["Settings JSON"]
    B --> G["Accessor delegates\n(GetId, GetTimestamp)"]
    B --> H["Content hash"]
    E --> I["Component template"]
    F --> I
    G --> J["Bulk operations"]
    H --> K["Change detection"]
```

The generator:

- Finds classes marked with `[ElasticsearchMappingContext]`
- Reads each `[Index<T>]`, `[DataStream<T>]`, or `[WiredStream<T>]` registration
- Walks the document type's properties to infer Elasticsearch field types
- Parses any `ConfigureAnalysis` / `ConfigureMappings` methods
- Emits a partial context class with everything the ingest channel needs

## Requirements and diagnostics

The generated code uses raw string literals and file-scoped namespaces, so the project needs **C# 11 or later** (`<LangVersion>11.0</LangVersion>`). A context can sit in the global namespace or nested in other `partial` types; the context and every type that contains it must be `partial`.

A context the generator cannot write is reported where it is declared, and nothing is generated for it:

| ID | Reported when |
|---|---|
| `EMAP001` | `AddField` is used on an object/nested field (use `AddProperty`) |
| `EMAP002` | `AddProperty` is used on a leaf field (use `AddField`) |
| `EMAP003` | the context, or a type that contains it, is not `partial` |
| `EMAP004` | the context is not a class (a struct, record or interface) |
| `EMAP005` | an index name, alias, data stream name, `Variant` or field name contains a quote, a backslash or a control character |
| `EMAP006` | a document type is registered twice in one context without a different `Variant` |
| `EMAP007` | a `[BatchIndexDate]` or `[LastUpdated]` property is not a `DateTimeOffset` or `DateTime` |
| `EMAP008` | the project's language version is older than C# 11 |
| `EMAP009` | `Shards` is 0 or below -1, or `Replicas` is below -1 (-1 omits the setting) |
| `ELASTIC001` | `[AiEnrichment<T>]` is applied twice for one document type |

A document type that is not public gets `internal` extension methods and resolver, and an `[Id]` or `[ContentHash]` property can be of any type (an `int` or a `Guid` is written as text).

:::{dropdown} What exactly gets generated?
For each type registration, the generator emits:

- **Mappings JSON** for the component template `properties` section
- **Settings JSON** with shards, replicas, refresh interval
- **Combined SHA-256 hash** for change detection (skips template updates when unchanged)
- **Accessor delegates** like `GetId`, `GetTimestamp`, `GetContentHash`, `SetBatchIndexDate`
- **Index/search strategy metadata** with write target, date pattern, data stream name, aliases
- **ConfigureAnalysis delegate** wired to your analysis configuration method
- **MappingsBuilder extensions** with strongly-typed per-property fluent methods
- **Analysis name accessors** for compile-time verified analyzer/tokenizer/filter references
:::
