// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Mappings.Definitions;

/// <summary>Marker interface for field definitions.</summary>
public interface IFieldDefinition
{
	/// <summary>The Elasticsearch field type.</summary>
	string Type { get; }

	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	JsonObject ToJson();
}

/// <summary>A text field definition.</summary>
/// <param name="Analyzer">The analyzer used at index time, and at search time unless a search analyzer is set. Null leaves the field mapping default (<c>standard</c>).</param>
/// <param name="SearchAnalyzer">The analyzer used at search time. Null: the same as <c>Analyzer</c>.</param>
/// <param name="Norms">Whether length normalization data is stored for scoring. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="CopyTo">The field the value is also copied into, for example to search several fields as one.</param>
/// <param name="TermVector">The term vector detail to store, for example <c>with_positions_offsets</c> (needed by the fast vector highlighter).</param>
/// <param name="MultiFields">Sub-fields that index the same value another way, by sub-field name.</param>
internal sealed record TextFieldDefinition(
	string? Analyzer = null,
	string? SearchAnalyzer = null,
	bool? Norms = null,
	bool? Index = null,
	string? CopyTo = null,
	string? TermVector = null,
	IReadOnlyDictionary<string, IFieldDefinition>? MultiFields = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "text";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Analyzer != null)
			obj["analyzer"] = Analyzer;

		if (SearchAnalyzer != null)
			obj["search_analyzer"] = SearchAnalyzer;

		if (Norms.HasValue)
			obj["norms"] = Norms.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		if (CopyTo != null)
			obj["copy_to"] = CopyTo;

		if (TermVector != null)
			obj["term_vector"] = TermVector;

		if (MultiFields is { Count: > 0 })
		{
			var fields = new JsonObject();
			foreach (var kvp in MultiFields)
				fields[kvp.Key] = kvp.Value.ToJson();
			obj["fields"] = fields;
		}

		return obj;
	}
}

/// <summary>A keyword field definition.</summary>
/// <param name="Normalizer">The name of a normalizer applied before indexing and at query time (for example to lowercase).</param>
/// <param name="IgnoreAbove">Values longer than this many characters are not indexed. Null leaves the Elasticsearch default (no limit).</param>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="CopyTo">The field the value is also copied into, for example to search several fields as one.</param>
/// <param name="MultiFields">Sub-fields that index the same value another way, by sub-field name.</param>
internal sealed record KeywordFieldDefinition(
	string? Normalizer = null,
	int? IgnoreAbove = null,
	bool? DocValues = null,
	bool? Index = null,
	string? CopyTo = null,
	IReadOnlyDictionary<string, IFieldDefinition>? MultiFields = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "keyword";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Normalizer != null)
			obj["normalizer"] = Normalizer;

		if (IgnoreAbove.HasValue)
			obj["ignore_above"] = IgnoreAbove.Value;

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		if (CopyTo != null)
			obj["copy_to"] = CopyTo;

		if (MultiFields is { Count: > 0 })
		{
			var fields = new JsonObject();
			foreach (var kvp in MultiFields)
				fields[kvp.Key] = kvp.Value.ToJson();
			obj["fields"] = fields;
		}

		return obj;
	}
}

/// <summary>A date field definition.</summary>
/// <param name="Format">The accepted date formats, separated by <c>||</c> (for example <c>strict_date_optional_time||epoch_millis</c>). Null leaves the Elasticsearch default.</param>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record DateFieldDefinition(string? Format = null, bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "date";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Format != null)
			obj["format"] = Format;

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A long field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record LongFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "long";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>An integer field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record IntegerFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "integer";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A short field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record ShortFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "short";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A byte field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record ByteFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "byte";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A double field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record DoubleFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "double";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A float field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record FloatFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "float";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A boolean field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record BooleanFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "boolean";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>An IP field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record IpFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "ip";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A geo_point field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record GeoPointFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "geo_point";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A geo_shape field definition.</summary>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record GeoShapeFieldDefinition(bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "geo_shape";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A nested field definition.</summary>
/// <param name="IncludeInParent">When true, the nested fields are also added to the parent document as flat fields.</param>
/// <param name="IncludeInRoot">When true, the nested fields are also added to the root document as flat fields.</param>
/// <param name="Properties">The sub-fields, by name.</param>
internal sealed record NestedFieldDefinition(
	bool? IncludeInParent = null,
	bool? IncludeInRoot = null,
	IReadOnlyDictionary<string, IFieldDefinition>? Properties = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "nested";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (IncludeInParent.HasValue)
			obj["include_in_parent"] = IncludeInParent.Value;

		if (IncludeInRoot.HasValue)
			obj["include_in_root"] = IncludeInRoot.Value;

		if (Properties is { Count: > 0 })
		{
			var props = new JsonObject();
			foreach (var kvp in Properties)
				props[kvp.Key] = kvp.Value.ToJson();
			obj["properties"] = props;
		}

		return obj;
	}
}

/// <summary>An object field definition.</summary>
/// <param name="Enabled">When false, the object is kept in <c>_source</c> but its content is neither parsed nor indexed.</param>
/// <param name="Properties">The sub-fields, by name.</param>
internal sealed record ObjectFieldDefinition(bool? Enabled = null, IReadOnlyDictionary<string, IFieldDefinition>? Properties = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "object";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Enabled.HasValue)
			obj["enabled"] = Enabled.Value;

		if (Properties is { Count: > 0 })
		{
			var props = new JsonObject();
			foreach (var kvp in Properties)
				props[kvp.Key] = kvp.Value.ToJson();
			obj["properties"] = props;
		}

		return obj;
	}
}

/// <summary>A completion field definition.</summary>
/// <param name="Analyzer">The analyzer used when indexing inputs. Null: <c>simple</c>.</param>
/// <param name="SearchAnalyzer">The analyzer used on the search text. Null: the same as <c>Analyzer</c>.</param>
internal sealed record CompletionFieldDefinition(string? Analyzer = null, string? SearchAnalyzer = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "completion";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Analyzer != null)
			obj["analyzer"] = Analyzer;

		if (SearchAnalyzer != null)
			obj["search_analyzer"] = SearchAnalyzer;

		return obj;
	}
}

/// <summary>A dense_vector field definition.</summary>
/// <param name="Dims">The number of dimensions every vector has.</param>
/// <param name="Similarity">The similarity for kNN search: <c>cosine</c>, <c>dot_product</c>, <c>l2_norm</c> or <c>max_inner_product</c>. Null leaves the Elasticsearch default.</param>
/// <param name="Index">Whether the vectors are indexed for kNN search. Null leaves the Elasticsearch default.</param>
internal sealed record DenseVectorFieldDefinition(int Dims, string? Similarity = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "dense_vector";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type,
			["dims"] = Dims
		};

		if (Similarity != null)
			obj["similarity"] = Similarity;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A semantic_text field definition.</summary>
/// <param name="InferenceId">The ID of the inference endpoint that creates the embeddings. Null leaves the Elasticsearch default.</param>
internal sealed record SemanticTextFieldDefinition(string? InferenceId = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "semantic_text";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (InferenceId != null)
			obj["inference_id"] = InferenceId;

		return obj;
	}
}

/// <summary>A search_as_you_type field definition.</summary>
/// <param name="Analyzer">The analyzer used at index time, and at search time unless a search analyzer is set. Null leaves the field mapping default (<c>standard</c>).</param>
/// <param name="SearchAnalyzer">The analyzer used at search time. Null: the same as <c>Analyzer</c>.</param>
/// <param name="MaxShingleSize">The largest shingle subfield (2 to 4). Elasticsearch defaults to 3.</param>
/// <param name="IndexOptions">What is stored in the index: <c>docs</c>, <c>freqs</c>, <c>positions</c> or <c>offsets</c>.</param>
internal sealed record SearchAsYouTypeFieldDefinition(
	string? Analyzer = null,
	string? SearchAnalyzer = null,
	int? MaxShingleSize = null,
	string? IndexOptions = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "search_as_you_type";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Analyzer != null)
			obj["analyzer"] = Analyzer;

		if (SearchAnalyzer != null)
			obj["search_analyzer"] = SearchAnalyzer;

		if (MaxShingleSize.HasValue)
			obj["max_shingle_size"] = MaxShingleSize.Value;

		if (IndexOptions != null)
			obj["index_options"] = IndexOptions;

		return obj;
	}
}

/// <summary>A flattened field definition.</summary>
/// <param name="DepthLimit">The deepest nesting of inner objects allowed. Elasticsearch defaults to 20.</param>
/// <param name="IgnoreAbove">Leaf values longer than this many characters are not indexed.</param>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record FlattenedFieldDefinition(int? DepthLimit = null, int? IgnoreAbove = null, bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "flattened";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DepthLimit.HasValue)
			obj["depth_limit"] = DepthLimit.Value;

		if (IgnoreAbove.HasValue)
			obj["ignore_above"] = IgnoreAbove.Value;

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A binary field definition.</summary>
/// <param name="DocValues">Whether the value is stored column-wise. Null leaves the Elasticsearch default (<c>false</c> for binary).</param>
/// <param name="Store">Whether the value is stored separately from <c>_source</c>. Null leaves the Elasticsearch default (<c>false</c>).</param>
internal sealed record BinaryFieldDefinition(bool? DocValues = null, bool? Store = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "binary";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Store.HasValue)
			obj["store"] = Store.Value;

		return obj;
	}
}

/// <summary>A range field definition (integer_range, long_range, float_range, double_range, date_range, ip_range).</summary>
/// <param name="RangeType">The range type: <c>integer_range</c>, <c>float_range</c>, <c>long_range</c>, <c>double_range</c>, <c>date_range</c> or <c>ip_range</c>.</param>
/// <param name="Coerce">Whether strings and fractions are converted to the range type. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record RangeFieldDefinition(string RangeType, bool? Coerce = null, bool? DocValues = null, bool? Index = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => RangeType;

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Coerce.HasValue)
			obj["coerce"] = Coerce.Value;

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>An alias field definition.</summary>
/// <param name="Path">The dotted path of the field the alias points to.</param>
internal sealed record AliasFieldDefinition(string Path) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "alias";

	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Type,
			["path"] = Path
		};
}

/// <summary>A join field definition.</summary>
/// <param name="Relations">The parent-child relations: parent name to the names of its children.</param>
internal sealed record JoinFieldDefinition(IReadOnlyDictionary<string, IReadOnlyList<string>> Relations) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "join";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var relations = new JsonObject();
		foreach (var kvp in Relations)
			relations[kvp.Key] = new JsonArray(kvp.Value.Select(v => JsonValue.Create(v)).ToArray());

		return new JsonObject
		{
			["type"] = Type,
			["relations"] = relations
		};
	}
}

/// <summary>A percolator field definition.</summary>
internal sealed record PercolatorFieldDefinition : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "percolator";

	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Type
		};
}

/// <summary>A rank_feature field definition.</summary>
/// <param name="PositiveScoreImpact">When false, a higher value lowers the relevance score. Elasticsearch defaults to true.</param>
internal sealed record RankFeatureFieldDefinition(bool? PositiveScoreImpact = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "rank_feature";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (PositiveScoreImpact.HasValue)
			obj["positive_score_impact"] = PositiveScoreImpact.Value;

		return obj;
	}
}

/// <summary>A rank_features field definition.</summary>
internal sealed record RankFeaturesFieldDefinition : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "rank_features";

	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Type
		};
}

/// <summary>A histogram field definition.</summary>
internal sealed record HistogramFieldDefinition : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "histogram";

	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Type
		};
}

/// <summary>A constant_keyword field definition.</summary>
/// <param name="Value">The value every document has. Null: the value of the first document indexed.</param>
internal sealed record ConstantKeywordFieldDefinition(string? Value = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "constant_keyword";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Value != null)
			obj["value"] = Value;

		return obj;
	}
}

/// <summary>A wildcard field definition.</summary>
/// <param name="IgnoreAbove">Values longer than this many characters are not indexed. Elasticsearch defaults to 2147483647 (no limit).</param>
internal sealed record WildcardFieldDefinition(int? IgnoreAbove = null) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "wildcard";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (IgnoreAbove.HasValue)
			obj["ignore_above"] = IgnoreAbove.Value;

		return obj;
	}
}

/// <summary>A token_count field definition.</summary>
/// <param name="Analyzer">The analyzer whose tokens are counted.</param>
/// <param name="EnablePositionIncrements">Whether position increments (for example of removed stop words) are counted. Elasticsearch defaults to true.</param>
/// <param name="DocValues">Whether the field is stored column-wise for sorting, aggregations and scripts. Null leaves the Elasticsearch default (<c>true</c>).</param>
/// <param name="Index">Whether the field is searchable. Null leaves the Elasticsearch default (<c>true</c>).</param>
internal sealed record TokenCountFieldDefinition(
	string? Analyzer = null,
	bool? EnablePositionIncrements = null,
	bool? DocValues = null,
	bool? Index = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "token_count";

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (Analyzer != null)
			obj["analyzer"] = Analyzer;

		if (EnablePositionIncrements.HasValue)
			obj["enable_position_increments"] = EnablePositionIncrements.Value;

		if (DocValues.HasValue)
			obj["doc_values"] = DocValues.Value;

		if (Index.HasValue)
			obj["index"] = Index.Value;

		return obj;
	}
}

/// <summary>A version field definition.</summary>
internal sealed record VersionFieldDefinition : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => "version";

	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Type
		};
}

/// <summary>A raw field definition with an arbitrary type and additional properties.</summary>
/// <param name="FieldType">The Elasticsearch field type, written as is.</param>
/// <param name="AdditionalProperties">The remaining mapping properties, merged into the field object.</param>
/// <param name="MultiFields">Sub-fields that index the same value another way, by sub-field name.</param>
internal sealed record RawFieldDefinition(
	string FieldType,
	JsonObject? AdditionalProperties = null,
	IReadOnlyDictionary<string, IFieldDefinition>? MultiFields = null
) : IFieldDefinition
{
	/// <inheritdoc/>
	public string Type => FieldType;

	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = Type
		};

		if (AdditionalProperties != null)
		{
			foreach (var kvp in AdditionalProperties)
				obj[kvp.Key] = kvp.Value?.DeepClone();
		}

		if (MultiFields is { Count: > 0 })
		{
			var fields = new JsonObject();
			foreach (var kvp in MultiFields)
				fields[kvp.Key] = kvp.Value.ToJson();
			obj["fields"] = fields;
		}

		return obj;
	}
}
