---
navigation_title: Mapping merge
---

# Mapping and analysis merge

When multiple document types share analysis components or field structures, you can merge one type's generated mapping and analysis into another. This avoids duplicating configuration and enables superset indices (one index holding multiple document shapes).

:::{important}
**Conflict rule:** the local definition always wins. A name or path already present on the builder is never overwritten by a merge source, and a clash with a merge source does not throw. When two merge sources define the same name, the first one you merge wins.
:::

## MappingsBuilder.Merge

### Merge from a static resolver

Merges all generated fields from another type's context:

```csharp
public MappingsBuilder<Product> ConfigureMappings(MappingsBuilder<Product> mappings) =>
    mappings.Merge<OtherDocument>(MyContext.OtherDocument);
```

Merging adds three things from `OtherDocument` that `Product` does not already have:

- every field path, including the sub-fields of an object that `Product` also has
- every runtime field
- every dynamic template, by name

`dynamic`, `_source` and `_meta` of the source are not copied. They describe the document type that owns the mapping, not its fields.

### Merge with overrides

Apply additional configuration to the merged type before merging:

```csharp
public MappingsBuilder<Product> ConfigureMappings(MappingsBuilder<Product> mappings) =>
    mappings.Merge<OtherDocument>(
        MyContext.OtherDocument,
        other => other.Title(f => f.Analyzer("english")));
```

### Merge from a resolved context

When the source uses `NameTemplate` and has a `CreateContext(...)` method:

```csharp
var otherContext = OtherMappingContext.Article.CreateContext("search", "prod");

mappings.Merge(otherContext);
```

## AnalysisBuilder.Merge

Include another type's analysis components in the current builder:

```csharp
public AnalysisBuilder ConfigureAnalysis(AnalysisBuilder analysis) =>
    analysis
        .Analyzer("local_analyzer", a => a.Custom().Tokenizer("standard").Filters("lowercase"))
        .Merge<OtherDocument>(MyContext.OtherDocument);
```

Same conflict rule: names already defined locally are never overwritten, and a name defined by two merge sources keeps the first.

:::{note}
`Merge` does not throw for a name clash, but a name defined twice directly on the same builder does: `Build()` throws an `ArgumentException` such as `The analyzer 'x' is defined more than once`. See [analysis validation](analysis.md#validation).
:::

## What an override does to a field

A field that `ConfigureMappings` or a `Merge` override configures is not always a new field: the generated mapping may already have it. What happens depends on the type the override gives it:

| The override gives the field | Result |
|---|---|
| The **same type** as the generated field | It adds to the field. Keys of the generated definition stay unless the override sets them, and a sub-field or sub-property the override declares wins over the generated one with the same name. |
| **Another type** | It replaces the definition. Keys the new type does not have are dropped, and only the `properties` (object, nested) or `fields` (a leaf) the new type can have are kept. |

```csharp
public class Article
{
    [Text(Analyzer = "english", Norms = false)]
    public string Title { get; set; }
}

public MappingsBuilder<Article> ConfigureMappings(MappingsBuilder<Article> mappings) => mappings
    .AddField("title.raw", f => f.Keyword());
```

The generated `title` keeps its `analyzer` and `norms` and gains the `raw` multi-field next to the `keyword` one the generator already added:

```json
"title": {
  "type": "text", "analyzer": "english", "norms": false,
  "fields": {
    "keyword": { "type": "keyword", "ignore_above": 256 },
    "raw": { "type": "keyword", "ignore_above": 256 }
  }
}
```

Had the override given `title` another type, for example `AddField("title", f => f.Keyword())`, the result would be `{ "type": "keyword", "fields": { "keyword": { ... } } }`. The `analyzer` and `norms` are gone, because Elasticsearch rejects them on a `keyword` field. Only the multi-fields survive.

A merge source never changes the type of a field the target has. When the source maps the same name as another kind of field, only what the target's field can hold is added: sub-properties for an object or nested field, multi-fields for a leaf.

## Use case: superset index

Combine multiple document types into a single index:

```csharp
[ElasticsearchMappingContext]
[Index<UnifiedDocument>(Name = "content", Configuration = typeof(UnifiedConfig))]
public static partial class ContentContext;

public class UnifiedConfig : IConfigureElasticsearch<UnifiedDocument>
{
    public AnalysisBuilder ConfigureAnalysis(AnalysisBuilder analysis) =>
        analysis
            .Merge<Article>(ArticleContext.Article)
            .Merge<BlogPost>(BlogContext.BlogPost);

    public MappingsBuilder<UnifiedDocument> ConfigureMappings(MappingsBuilder<UnifiedDocument> mappings) =>
        mappings
            .Merge<Article>(ArticleContext.Article)
            .Merge<BlogPost>(BlogContext.BlogPost);

    public IReadOnlyDictionary<string, string>? IndexSettings => null;
}
```

The `UnifiedDocument` index gets fields from both `Article` and `BlogPost`, plus any fields declared directly on `UnifiedDocument`.

## AddField and AddProperty

In addition to `Merge`, `MappingsBuilder` provides methods for adding individual fields not present on the CLR type.

### AddField: add a multi-field (sub-field)

Adds a sub-field under an existing leaf field's `fields` container:

```csharp
mappings.AddField("title.raw", f => f.Keyword().IgnoreAbove(256));
// Result: "title": { "type": "text", "fields": { "keyword": { ... }, "raw": { "type": "keyword", "ignore_above": 256 } } }
```

### AddProperty: add a sub-property

Adds a sub-property under an existing object field's `properties` container:

```csharp
mappings.AddProperty("address.zip_code", f => f.Keyword());
// Result: "address": { "type": "object", "properties": { "zip_code": { "type": "keyword" } } }
```

:::{note}
The generator reports diagnostics (`EMAP001`, `EMAP002`) if you use the wrong method. `AddField` is for leaf-type parents (text, keyword). `AddProperty` is for object/nested parents.
:::

## Order of operations

When the channel bootstraps, mappings are composed in this order:

1. Generated base mapping from field attributes on the CLR type
2. `ConfigureMappings` field overrides (`AddField`, `AddProperty`, generated extension methods), shallow paths before deep ones, so a parent is always there before its children
3. Runtime fields (added to the `runtime` section)
4. Dynamic templates (appended in declaration order)
5. Merge sources, last and additively: whatever the mapping already has, from steps 1 to 4, wins

```mermaid
flowchart LR
    A["1 Generated base mapping"] --> B["2 Field overrides<br/>AddField, AddProperty, extensions"]
    B --> C["3 Runtime fields"]
    C --> D["4 Dynamic templates"]
    D --> E["5 Merge sources<br/>additive, the target wins"]
    E --> F["Mappings JSON"]
```

Because merge sources come last, a field or dynamic template you declare on the target always beats one a source brings. `Merge<TOther>(resolver, overrides)` applies its `overrides` to the source's mapping first and then merges the result as a source.
