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

`Elastic.Mapping` targets `netstandard2.0`, `net8.0` and `net10.0`. The generated code compiles on all of them, `netstandard2.0` included, and its `IgnoredProperties` and `TextFields` are `IReadOnlyCollection<string>` for that reason.

A context the generator cannot write is reported where it is declared, and nothing is generated for it. The diagnostics are `EMAP001` to `EMAP009` and `ELASTIC001`: see [generator diagnostics](generator-diagnostics.md) for each one, with the fix.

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

## Native AOT and trimming

`Elastic.Mapping` is built with the trim and AOT analyzers on, and CI publishes a Native AOT program that uses a generated context on Linux, macOS and Windows.

- **Generated code does not use reflection.** Field names, the mappings and settings JSON, the hash and the type metadata are constants emitted at compile time, and the generator runs at build time.
- **There is one reflection fallback.** `TypeFieldMetadataResolver` discovers a type that is not in a mapping context from its public properties. The members that can reach it carry `RequiresUnreferencedCode` (on `net8.0` and later), so the trimmer warns where you use them. Declare the type in an `[ElasticsearchMappingContext]` and it never runs.
- **Serialization is yours.** Pass a `System.Text.Json` source-generated `JsonSerializerContext` for the pipeline to be AOT safe from end to end.

## Read in this order

1. [Why mapping as code](why-mapping-as-code.md): what the attributes replace and what you get for it
2. [Field attributes](field-attributes.md): the attribute for every field type
3. [Code-driven mappings](code-driven-mappings.md): `IConfigureElasticsearch`, configuration classes and the generated `MappingsBuilder` extensions
4. [Analysis](analysis.md) and [strongly-typed analysis names](strongly-typed-analysis-names.md): analyzers, tokenizers and filters, checked at compile time
5. [Dynamic templates](dynamic-templates.md) and [runtime fields](runtime-fields.md)
6. [Merge strategies](merge-strategies.md): combining mappings from several sources
7. [How it deploys](how-it-deploys.md): what happens to the templates when your application starts
8. [Integration with Elastic.Ingest](integration-with-ingest.md): how a channel uses the generated context
9. [Generator diagnostics](generator-diagnostics.md): the errors the generator reports, and the fix for each

Next in the path: [choose where documents go](../index-management/index.md).
