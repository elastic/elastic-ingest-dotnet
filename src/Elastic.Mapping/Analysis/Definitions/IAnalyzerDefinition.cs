// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Analysis.Definitions;

/// <summary>Marker interface for analyzer definitions.</summary>
public interface IAnalyzerDefinition
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	JsonObject ToJson();
}

/// <summary>A custom analyzer definition with configurable tokenizer and filters.</summary>
/// <param name="Tokenizer">The name of the tokenizer that splits the text into tokens.</param>
/// <param name="Filters">The names of the token filters, applied in order after the tokenizer.</param>
/// <param name="CharFilters">The names of the character filters, applied in order before the tokenizer.</param>
internal sealed record CustomAnalyzerDefinition(string Tokenizer, IReadOnlyList<string> Filters, IReadOnlyList<string> CharFilters) : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "custom",
			["tokenizer"] = Tokenizer
		};

		if (Filters.Count > 0)
			obj["filter"] = new JsonArray(Filters.Select(f => JsonValue.Create(f)).ToArray());

		if (CharFilters.Count > 0)
			obj["char_filter"] = new JsonArray(CharFilters.Select(cf => JsonValue.Create(cf)).ToArray());

		return obj;
	}
}

/// <summary>A pattern analyzer definition.</summary>
/// <param name="Pattern">The Java regular expression that splits the text into terms; it matches the separators, not the terms.</param>
/// <param name="Lowercase">Whether terms are lowercased. Elasticsearch defaults to true.</param>
/// <param name="Stopwords">A predefined stop word list (for example <c>_english_</c>, see <see cref="BuiltInAnalysis.StopWords"/>) or <c>_none_</c>. Omitted: the Elasticsearch default of the analyzer.</param>
internal sealed record PatternAnalyzerDefinition(string Pattern, bool Lowercase = true, string? Stopwords = null) : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "pattern",
			["pattern"] = Pattern,
			["lowercase"] = Lowercase
		};

		if (Stopwords != null)
			obj["stopwords"] = Stopwords;

		return obj;
	}
}

/// <summary>A standard analyzer definition with optional stopwords.</summary>
/// <param name="Stopwords">A predefined stop word list (for example <c>_english_</c>, see <see cref="BuiltInAnalysis.StopWords"/>) or <c>_none_</c>. Omitted: the Elasticsearch default of the analyzer.</param>
/// <param name="MaxTokenLength">The longest token kept; a longer token is split at this length. Elasticsearch defaults to 255.</param>
internal sealed record StandardAnalyzerDefinition(string? Stopwords = null, int? MaxTokenLength = null) : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "standard"
		};

		if (Stopwords != null)
			obj["stopwords"] = Stopwords;

		if (MaxTokenLength.HasValue)
			obj["max_token_length"] = MaxTokenLength.Value;

		return obj;
	}
}

/// <summary>A simple analyzer definition.</summary>
internal sealed record SimpleAnalyzerDefinition : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "simple"
		};
}

/// <summary>A whitespace analyzer definition.</summary>
internal sealed record WhitespaceAnalyzerDefinition : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "whitespace"
		};
}

/// <summary>A keyword analyzer definition (no tokenization).</summary>
internal sealed record KeywordAnalyzerDefinition : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "keyword"
		};
}

/// <summary>A language-specific analyzer definition.</summary>
/// <param name="Language">The built-in language analyzer, such as <c>english</c> (see <see cref="BuiltInAnalysis.Analyzers.Language"/>).</param>
internal sealed record LanguageAnalyzerDefinition(string Language) : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = Language
		};
}

/// <summary>A fingerprint analyzer definition.</summary>
/// <param name="Separator">The character that joins the sorted, de-duplicated tokens into the fingerprint. Elasticsearch defaults to a space.</param>
/// <param name="MaxOutputSize">The longest fingerprint emitted; a longer one is dropped. Elasticsearch defaults to 255.</param>
/// <param name="Stopwords">A predefined stop word list (for example <c>_english_</c>, see <see cref="BuiltInAnalysis.StopWords"/>) or <c>_none_</c>. Omitted: the Elasticsearch default of the analyzer.</param>
internal sealed record FingerprintAnalyzerDefinition(char? Separator = null, int? MaxOutputSize = null, string? Stopwords = null) : IAnalyzerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "fingerprint"
		};

		if (Separator.HasValue)
			obj["separator"] = Separator.Value.ToString();

		if (MaxOutputSize.HasValue)
			obj["max_output_size"] = MaxOutputSize.Value;

		if (Stopwords != null)
			obj["stopwords"] = Stopwords;

		return obj;
	}
}
