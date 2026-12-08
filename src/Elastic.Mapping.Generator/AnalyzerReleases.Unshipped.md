### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
ELASTIC001 | Elastic.Mapping | Error | Only one [AiEnrichment<T>] is allowed per entity type across all mapping contexts.
EMAP001 | Elastic.Mapping | Error | AddField used on an object/nested parent field; use AddProperty instead.
EMAP002 | Elastic.Mapping | Error | AddProperty used on a leaf parent field; use AddField instead.
EMAP003 | Elastic.Mapping | Error | A mapping context, and the types that contain it, must be partial.
EMAP004 | Elastic.Mapping | Error | A mapping context must be a class (not a struct, record or interface).
EMAP005 | Elastic.Mapping | Error | A mapping name contains a quote, a backslash or a control character.
EMAP006 | Elastic.Mapping | Error | A document type is registered more than once in a context without a Variant.
EMAP007 | Elastic.Mapping | Error | A [Timestamp], [LastUpdated] or [BatchIndexDate] property is not a DateTimeOffset or DateTime.
EMAP008 | Elastic.Mapping | Error | The language version is older than C# 11, which the generated code needs.
EMAP009 | Elastic.Mapping | Error | A shard or replica count that Elasticsearch would reject.
