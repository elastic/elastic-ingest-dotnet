// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#pragma warning disable CA1720 // Identifier contains type name - intentional, matches Elasticsearch field types

using System.Text.Json.Nodes;
using Elastic.Mapping.Mappings.Definitions;

namespace Elastic.Mapping.Mappings.Builders;

/// <summary>Builder for selecting and configuring a field type.</summary>
public sealed class FieldBuilder
{
	private IFieldDefinition? _definition;
	private object? _typeBuilder;

	/// <summary>Creates a text field.</summary>
	public TextFieldBuilder Text()
	{
		if (_typeBuilder is TextFieldBuilder tb)
			return tb;
		var result = new TextFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a keyword field.</summary>
	public KeywordFieldBuilder Keyword()
	{
		if (_typeBuilder is KeywordFieldBuilder kb)
			return kb;
		var result = new KeywordFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a date field.</summary>
	public DateFieldBuilder Date()
	{
		if (_typeBuilder is DateFieldBuilder db)
			return db;
		var result = new DateFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a long field.</summary>
	public LongFieldBuilder Long()
	{
		if (_typeBuilder is LongFieldBuilder lb)
			return lb;
		var result = new LongFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates an integer field.</summary>
	public IntegerFieldBuilder Integer()
	{
		if (_typeBuilder is IntegerFieldBuilder ib)
			return ib;
		var result = new IntegerFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a short field.</summary>
	public ShortFieldBuilder Short()
	{
		if (_typeBuilder is ShortFieldBuilder sb)
			return sb;
		var result = new ShortFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a byte field.</summary>
	public ByteFieldBuilder Byte()
	{
		if (_typeBuilder is ByteFieldBuilder bb)
			return bb;
		var result = new ByteFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a double field.</summary>
	public DoubleFieldBuilder Double()
	{
		if (_typeBuilder is DoubleFieldBuilder dob)
			return dob;
		var result = new DoubleFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a float field.</summary>
	public FloatFieldBuilder Float()
	{
		if (_typeBuilder is FloatFieldBuilder fb)
			return fb;
		var result = new FloatFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a boolean field.</summary>
	public BooleanFieldBuilder Boolean()
	{
		if (_typeBuilder is BooleanFieldBuilder boolb)
			return boolb;
		var result = new BooleanFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates an IP field.</summary>
	public IpFieldBuilder Ip()
	{
		if (_typeBuilder is IpFieldBuilder ipb)
			return ipb;
		var result = new IpFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a geo_point field.</summary>
	public GeoPointFieldBuilder GeoPoint()
	{
		if (_typeBuilder is GeoPointFieldBuilder gpb)
			return gpb;
		var result = new GeoPointFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a geo_shape field.</summary>
	public GeoShapeFieldBuilder GeoShape()
	{
		if (_typeBuilder is GeoShapeFieldBuilder gsb)
			return gsb;
		var result = new GeoShapeFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a nested field.</summary>
	public NestedFieldBuilder Nested()
	{
		if (_typeBuilder is NestedFieldBuilder nb)
			return nb;
		var result = new NestedFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates an object field.</summary>
	public ObjectFieldBuilder Object()
	{
		if (_typeBuilder is ObjectFieldBuilder ob)
			return ob;
		var result = new ObjectFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a completion field.</summary>
	public CompletionFieldBuilder Completion()
	{
		if (_typeBuilder is CompletionFieldBuilder cb)
			return cb;
		var result = new CompletionFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a dense_vector field.</summary>
	public DenseVectorFieldBuilder DenseVector()
	{
		if (_typeBuilder is DenseVectorFieldBuilder dvb)
			return dvb;
		var result = new DenseVectorFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a semantic_text field.</summary>
	public SemanticTextFieldBuilder SemanticText()
	{
		if (_typeBuilder is SemanticTextFieldBuilder stb)
			return stb;
		var result = new SemanticTextFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a search_as_you_type field.</summary>
	public SearchAsYouTypeFieldBuilder SearchAsYouType()
	{
		if (_typeBuilder is SearchAsYouTypeFieldBuilder saytb)
			return saytb;
		var result = new SearchAsYouTypeFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a flattened field.</summary>
	public FlattenedFieldBuilder Flattened()
	{
		if (_typeBuilder is FlattenedFieldBuilder flatb)
			return flatb;
		var result = new FlattenedFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a binary field.</summary>
	public BinaryFieldBuilder Binary()
	{
		if (_typeBuilder is BinaryFieldBuilder binb)
			return binb;
		var result = new BinaryFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a range field.</summary>
	public RangeFieldBuilder Range(string rangeType) => new(this, rangeType);

	/// <summary>Creates an alias field.</summary>
	public FieldBuilder Alias(string path)
	{
		_typeBuilder = null;
		_definition = new AliasFieldDefinition(path);
		return this;
	}

	/// <summary>Creates a percolator field.</summary>
	public FieldBuilder Percolator()
	{
		_typeBuilder = null;
		_definition = new PercolatorFieldDefinition();
		return this;
	}

	/// <summary>Creates a rank_feature field.</summary>
	public RankFeatureFieldBuilder RankFeature()
	{
		if (_typeBuilder is RankFeatureFieldBuilder rfb)
			return rfb;
		var result = new RankFeatureFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a rank_features field.</summary>
	public FieldBuilder RankFeatures()
	{
		_typeBuilder = null;
		_definition = new RankFeaturesFieldDefinition();
		return this;
	}

	/// <summary>Creates a histogram field.</summary>
	public FieldBuilder Histogram()
	{
		_typeBuilder = null;
		_definition = new HistogramFieldDefinition();
		return this;
	}

	/// <summary>Creates a constant_keyword field.</summary>
	public ConstantKeywordFieldBuilder ConstantKeyword()
	{
		if (_typeBuilder is ConstantKeywordFieldBuilder ckb)
			return ckb;
		var result = new ConstantKeywordFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a wildcard field.</summary>
	public WildcardFieldBuilder Wildcard()
	{
		if (_typeBuilder is WildcardFieldBuilder wb)
			return wb;
		var result = new WildcardFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a token_count field.</summary>
	public TokenCountFieldBuilder TokenCount()
	{
		if (_typeBuilder is TokenCountFieldBuilder tcb)
			return tcb;
		var result = new TokenCountFieldBuilder(this);
		_typeBuilder = result;
		return result;
	}

	/// <summary>Creates a version field.</summary>
	public FieldBuilder Version()
	{
		_typeBuilder = null;
		_definition = new VersionFieldDefinition();
		return this;
	}

	/// <summary>Creates a raw field with an arbitrary type and properties.</summary>
	public RawFieldBuilder Raw(string type) => new(this, type);

	internal void SetDefinition(IFieldDefinition definition) => _definition = definition;

	/// <summary>Gets the field definition. Used by generated code.</summary>
	public IFieldDefinition GetDefinition() =>
		_definition ?? throw new InvalidOperationException("No field type was selected. Call Text(), Keyword(), Date(), etc.");
}

/// <summary>Builder for multi-fields within a field.</summary>
public sealed class MultiFieldBuilder
{
	private IFieldDefinition? _definition;

	/// <summary>Creates a keyword multi-field.</summary>
	public KeywordMultiFieldBuilder Keyword() => new(this);

	/// <summary>Creates a text multi-field.</summary>
	public TextMultiFieldBuilder Text() => new(this);

	/// <summary>Creates a search_as_you_type multi-field.</summary>
	public SearchAsYouTypeMultiFieldBuilder SearchAsYouType() => new(this);

	/// <summary>Creates a semantic_text multi-field.</summary>
	public SemanticTextMultiFieldBuilder SemanticText() => new(this);

	/// <summary>Creates a completion multi-field.</summary>
	public CompletionMultiFieldBuilder Completion() => new(this);

	/// <summary>Creates a dense_vector multi-field.</summary>
	public DenseVectorMultiFieldBuilder DenseVector() => new(this);

	/// <summary>Creates a constant_keyword multi-field.</summary>
	public ConstantKeywordMultiFieldBuilder ConstantKeyword() => new(this);

	/// <summary>Creates a wildcard multi-field.</summary>
	public WildcardMultiFieldBuilder Wildcard() => new(this);

	/// <summary>Creates a token_count multi-field.</summary>
	public TokenCountMultiFieldBuilder TokenCount() => new(this);

	/// <summary>Creates a raw multi-field with an arbitrary type and properties.</summary>
	public RawMultiFieldBuilder Raw(string type) => new(this, type);

	internal void SetDefinition(IFieldDefinition definition) => _definition = definition;

	/// <summary>Gets the field definition. Used by generated code.</summary>
	public IFieldDefinition GetDefinition() => _definition ?? throw new InvalidOperationException("No multi-field type was selected.");
}

/// <summary>Builder for keyword multi-fields.</summary>
public sealed class KeywordMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _normalizer;
	private int? _ignoreAbove;

	internal KeywordMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the normalizer.</summary>
	public KeywordMultiFieldBuilder Normalizer(string normalizer)
	{
		_normalizer = normalizer;
		return this;
	}

	/// <summary>Sets the ignore_above value.</summary>
	public KeywordMultiFieldBuilder IgnoreAbove(int ignoreAbove)
	{
		_ignoreAbove = ignoreAbove;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(KeywordMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new KeywordFieldDefinition(builder._normalizer, builder._ignoreAbove));
		return builder._parent;
	}
}

/// <summary>Builder for text multi-fields.</summary>
public sealed class TextMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _analyzer;
	private string? _searchAnalyzer;
	private string? _termVector;

	internal TextMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the analyzer.</summary>
	public TextMultiFieldBuilder Analyzer(string analyzer)
	{
		_analyzer = analyzer;
		return this;
	}

	/// <summary>Sets the search analyzer.</summary>
	public TextMultiFieldBuilder SearchAnalyzer(string searchAnalyzer)
	{
		_searchAnalyzer = searchAnalyzer;
		return this;
	}

	/// <summary>Sets the term_vector option (e.g. "with_positions_offsets").</summary>
	public TextMultiFieldBuilder TermVector(string termVector)
	{
		_termVector = termVector;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(TextMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new TextFieldDefinition(builder._analyzer, builder._searchAnalyzer, TermVector: builder._termVector));
		return builder._parent;
	}
}

/// <summary>Builder for search_as_you_type multi-fields.</summary>
public sealed class SearchAsYouTypeMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _analyzer;
	private string? _searchAnalyzer;
	private int? _maxShingleSize;
	private string? _indexOptions;

	internal SearchAsYouTypeMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the analyzer.</summary>
	public SearchAsYouTypeMultiFieldBuilder Analyzer(string analyzer)
	{
		_analyzer = analyzer;
		return this;
	}

	/// <summary>Sets the search analyzer.</summary>
	public SearchAsYouTypeMultiFieldBuilder SearchAnalyzer(string searchAnalyzer)
	{
		_searchAnalyzer = searchAnalyzer;
		return this;
	}

	/// <summary>Sets the max shingle size.</summary>
	public SearchAsYouTypeMultiFieldBuilder MaxShingleSize(int size)
	{
		_maxShingleSize = size;
		return this;
	}

	/// <summary>Sets the index_options (e.g. "offsets" for highlighting).</summary>
	public SearchAsYouTypeMultiFieldBuilder IndexOptions(string indexOptions)
	{
		_indexOptions = indexOptions;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(SearchAsYouTypeMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(
			new SearchAsYouTypeFieldDefinition(builder._analyzer, builder._searchAnalyzer, builder._maxShingleSize, builder._indexOptions)
		);
		return builder._parent;
	}
}

/// <summary>Builder for semantic_text multi-fields.</summary>
public sealed class SemanticTextMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _inferenceId;

	internal SemanticTextMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the inference ID.</summary>
	public SemanticTextMultiFieldBuilder InferenceId(string inferenceId)
	{
		_inferenceId = inferenceId;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(SemanticTextMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new SemanticTextFieldDefinition(builder._inferenceId));
		return builder._parent;
	}
}

/// <summary>Builder for completion multi-fields.</summary>
public sealed class CompletionMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _analyzer;
	private string? _searchAnalyzer;

	internal CompletionMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the analyzer.</summary>
	public CompletionMultiFieldBuilder Analyzer(string analyzer)
	{
		_analyzer = analyzer;
		return this;
	}

	/// <summary>Sets the search analyzer.</summary>
	public CompletionMultiFieldBuilder SearchAnalyzer(string searchAnalyzer)
	{
		_searchAnalyzer = searchAnalyzer;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(CompletionMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new CompletionFieldDefinition(builder._analyzer, builder._searchAnalyzer));
		return builder._parent;
	}
}

/// <summary>Builder for dense_vector multi-fields.</summary>
public sealed class DenseVectorMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private int _dims;
	private string? _similarity;
	private bool? _index;

	internal DenseVectorMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the dimensions.</summary>
	public DenseVectorMultiFieldBuilder Dims(int dims)
	{
		_dims = dims;
		return this;
	}

	/// <summary>Sets the similarity measure.</summary>
	public DenseVectorMultiFieldBuilder Similarity(string similarity)
	{
		_similarity = similarity;
		return this;
	}

	/// <summary>Sets whether the field is indexed.</summary>
	public DenseVectorMultiFieldBuilder Index(bool index)
	{
		_index = index;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(DenseVectorMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new DenseVectorFieldDefinition(builder._dims, builder._similarity, builder._index));
		return builder._parent;
	}
}

/// <summary>Builder for constant_keyword multi-fields.</summary>
public sealed class ConstantKeywordMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _value;

	internal ConstantKeywordMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the constant value.</summary>
	public ConstantKeywordMultiFieldBuilder Value(string value)
	{
		_value = value;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(ConstantKeywordMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new ConstantKeywordFieldDefinition(builder._value));
		return builder._parent;
	}
}

/// <summary>Builder for wildcard multi-fields.</summary>
public sealed class WildcardMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private int? _ignoreAbove;

	internal WildcardMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the ignore_above value.</summary>
	public WildcardMultiFieldBuilder IgnoreAbove(int ignoreAbove)
	{
		_ignoreAbove = ignoreAbove;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(WildcardMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new WildcardFieldDefinition(builder._ignoreAbove));
		return builder._parent;
	}
}

/// <summary>Builder for token_count multi-fields.</summary>
public sealed class TokenCountMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private string? _analyzer;
	private bool? _enablePositionIncrements;
	private bool? _docValues;
	private bool? _index;

	internal TokenCountMultiFieldBuilder(MultiFieldBuilder parent) => _parent = parent;

	/// <summary>Sets the analyzer used to break the string into tokens.</summary>
	public TokenCountMultiFieldBuilder Analyzer(string analyzer)
	{
		_analyzer = analyzer;
		return this;
	}

	/// <summary>Sets whether position increments are counted.</summary>
	public TokenCountMultiFieldBuilder EnablePositionIncrements(bool enable)
	{
		_enablePositionIncrements = enable;
		return this;
	}

	/// <summary>Sets whether doc_values are enabled.</summary>
	public TokenCountMultiFieldBuilder DocValues(bool docValues)
	{
		_docValues = docValues;
		return this;
	}

	/// <summary>Sets whether the field is indexed.</summary>
	public TokenCountMultiFieldBuilder Index(bool index)
	{
		_index = index;
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(TokenCountMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new TokenCountFieldDefinition(builder._analyzer, builder._enablePositionIncrements, builder._docValues, builder._index));
		return builder._parent;
	}
}

/// <summary>Builder for raw multi-fields with an arbitrary type and properties.</summary>
public sealed class RawMultiFieldBuilder
{
	private readonly MultiFieldBuilder _parent;
	private readonly string _type;
	private readonly JsonObject _properties = [];

	internal RawMultiFieldBuilder(MultiFieldBuilder parent, string type)
	{
		_parent = parent;
		_type = type;
	}

	/// <summary>Sets an arbitrary property on the field definition.</summary>
	public RawMultiFieldBuilder Set(string key, string value)
	{
		_properties[key] = value;
		return this;
	}

	/// <summary>Sets an arbitrary boolean property on the field definition.</summary>
	public RawMultiFieldBuilder Set(string key, bool value)
	{
		_properties[key] = value;
		return this;
	}

	/// <summary>Sets an arbitrary integer property on the field definition.</summary>
	public RawMultiFieldBuilder Set(string key, int value)
	{
		_properties[key] = value;
		return this;
	}

	/// <summary>Sets an arbitrary JSON node property on the field definition.</summary>
	public RawMultiFieldBuilder Set(string key, JsonNode? value)
	{
		_properties[key] = value?.DeepClone();
		return this;
	}

	/// <summary>Merges all entries from the given JSON object into the field definition.</summary>
	public RawMultiFieldBuilder Properties(JsonObject properties)
	{
		foreach (var kvp in properties)
			_properties[kvp.Key] = kvp.Value?.DeepClone();
		return this;
	}

	/// <summary>Implicit conversion finalizes the builder and returns the parent.</summary>
	public static implicit operator MultiFieldBuilder(RawMultiFieldBuilder builder)
	{
		builder._parent.SetDefinition(new RawFieldDefinition(builder._type, builder._properties));
		return builder._parent;
	}
}
