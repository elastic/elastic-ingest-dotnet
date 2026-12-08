---
navigation_title: Generator diagnostics
---

# Generator diagnostics

The mapping source generator reports a problem as a compiler error at the place that causes it, and generates nothing for the context it could not write. The only message you get for that context is the diagnostic, not a pile of follow-on compile errors from missing generated code. Every diagnostic is an error with the category `Elastic.Mapping`.

| ID | Reported when |
|----|---------------|
| [`EMAP001`](#emap001) | `AddField` is used on an object or nested field |
| [`EMAP002`](#emap002) | `AddProperty` is used on a leaf field |
| [`EMAP003`](#emap003) | the context, or a type that contains it, is not `partial` |
| [`EMAP004`](#emap004) | the context is not a class |
| [`EMAP005`](#emap005) | a name contains a quote, a backslash or a control character |
| [`EMAP006`](#emap006) | a document type is registered twice without a different `Variant` |
| [`EMAP007`](#emap007) | a `[BatchIndexDate]` or `[LastUpdated]` property is not a date |
| [`EMAP008`](#emap008) | the project's language version is older than C# 11 |
| [`EMAP009`](#emap009) | `Shards` is 0 or below -1, or `Replicas` is below -1 |
| [`ELASTIC001`](#elastic001) | `[AiEnrichment<T>]` is applied twice for one document type |

## EMAP001

**`'{0}' is an object/nested field. Use AddProperty("{1}", ...) instead of AddField to add sub-property '{2}'.`**

In a `ConfigureMappings` method, `AddField` adds a multi-field to a leaf field (a `text` that also has a `keyword` sub-field). A sub-property of an object or nested field is added with `AddProperty`.

```csharp
// "address" is an object field: its members are properties
mappings.AddProperty("address.zip_code", f => f.Keyword());   // right
mappings.AddField("address.zip_code", f => f.Keyword());      // EMAP001
```

## EMAP002

**`'{0}' is a '{3}' (leaf) field. Use AddField("{1}", ...) instead of AddProperty to add multi-field '{2}'.`**

The mirror of `EMAP001`. A `text`, `keyword` or other leaf field takes multi-fields through `AddField`.

```csharp
// "title" is a text field: its sub-fields are multi-fields
mappings.AddField("title.raw", f => f.Keyword());          // right
mappings.AddProperty("title.raw", f => f.Keyword());       // EMAP002
```

See [code-driven mappings](code-driven-mappings.md) and [merge strategies](merge-strategies.md).

## EMAP003

**`'{0}' must be declared partial: the generator adds the mappings to it`**

The generator adds a part to your context class, so the class and every type that contains it must be `partial`. A context in the global namespace, or nested in other `partial` types, is fine.

```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
public static class MyContext;          // EMAP003: add `partial`
```

## EMAP004

**`'{0}' is a {1}: declare the mapping context as a static partial class`**

A mapping context is a class. A struct, a record or an interface cannot carry it.

## EMAP005

**`'{0}' is not a valid {1}: a quote, a backslash or a control character cannot be written into the generated code`**

Index names and aliases, a date pattern, a refresh interval, a mapping version, the type, dataset and namespace of a data stream, a `Variant` and field names are copied into generated C# and JSON text. A double quote, a backslash or a control character in one of them is reported instead of being escaped. Rename it.

## EMAP006

**`'{0}' is registered more than once in '{1}': set a different Variant on each registration`**

One context can register the same document type more than once, for example as a primary and a secondary index. Each registration needs a `Variant` so the generated members get different names.

```csharp
[ElasticsearchMappingContext]
[Index<Product>(Name = "products")]
[Index<Product>(Name = "products-semantic", Variant = "Semantic")]
public static partial class MyContext;
```

## EMAP007

**`[{0}] property '{1}' is a '{2}': it must be a DateTimeOffset or a DateTime (nullable or not)`**

The workflows stamp `[BatchIndexDate]` and `[LastUpdated]` with the batch time. The property has to hold a date. `DateTimeOffset`, `DateTime` and their nullable forms work.

## EMAP008

**`The code generated for mapping context '{0}' needs C# 11 or later, this project uses C# {1}: set <LangVersion>11.0</LangVersion> or later`**

The generated code uses raw string literals and file-scoped namespaces. Set the language version in the project that declares the context:

```xml
<PropertyGroup>
  <LangVersion>11.0</LangVersion>
</PropertyGroup>
```

Projects that target `net8.0` or later already use C# 12 or newer by default. This one shows up on `netstandard2.0` and older `net` targets.

## EMAP009

**`{0} is {1}: use {2}`**

`-1` is the default of `Shards` and `Replicas` and leaves the setting out of the index settings, which Elasticsearch Serverless needs. Any other value has to be one Elasticsearch accepts: at least 1 shard, at least 0 replicas. The generator used to drop `Shards = 0` and negative values without a word.

```csharp
[Index<Product>(Name = "products", Shards = 1, Replicas = 0)]
```

## ELASTIC001

**`Only one [AiEnrichment<{0}>] is allowed across all mapping contexts. Remove the duplicate from '{1}'.`**

An [AI enrichment](../ai-enrichment.md) is declared once per document type, across all contexts of the assembly. The diagnostic points at the attribute that repeats it.

## Seeing the generated code

To read what the generator wrote, set `EmitCompilerGeneratedFiles` in the project and look under `obj/GeneratedFiles`:

```xml
<PropertyGroup>
  <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
</PropertyGroup>
```
