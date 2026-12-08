// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Analysis.Definitions;

/// <summary>Marker interface for tokenizer definitions.</summary>
public interface ITokenizerDefinition
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	JsonObject ToJson();
}

/// <summary>A pattern tokenizer definition.</summary>
/// <param name="Pattern">The Java regular expression used to split the text, or to match tokens when <c>Group</c> is 0 or more.</param>
/// <param name="Flags">Java regular expression flags, separated by <c>|</c> (for example <c>CASE_INSENSITIVE|COMMENTS</c>). Omitted when null.</param>
/// <param name="Group">The capture group to extract as the token. The default 0 is not sent, and Elasticsearch then splits on the pattern (its own default is <c>-1</c>); pass 1 or more to extract that group.</param>
internal sealed record PatternTokenizerDefinition(string Pattern, string? Flags = null, int Group = 0) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "pattern",
			["pattern"] = Pattern
		};

		if (Flags != null)
			obj["flags"] = Flags;

		if (Group != 0)
			obj["group"] = Group;

		return obj;
	}
}

/// <summary>A char_group tokenizer definition.</summary>
/// <param name="TokenizeOnChars">The characters to split on: single characters, or the classes <c>whitespace</c>, <c>letter</c>, <c>digit</c>, <c>punctuation</c>, <c>symbol</c>.</param>
/// <param name="MaxTokenLength">The longest token kept; a longer token is split at this length. Elasticsearch defaults to 255.</param>
internal sealed record CharGroupTokenizerDefinition(IReadOnlyList<string> TokenizeOnChars, int? MaxTokenLength = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "char_group",
			["tokenize_on_chars"] = new JsonArray(TokenizeOnChars.Select(c => JsonValue.Create(c)).ToArray())
		};

		if (MaxTokenLength.HasValue)
			obj["max_token_length"] = MaxTokenLength.Value;

		return obj;
	}
}

/// <summary>An edge_ngram tokenizer definition.</summary>
/// <param name="MinGram">The shortest gram to emit. Elasticsearch defaults to 1.</param>
/// <param name="MaxGram">The longest gram to emit. Elasticsearch defaults to 2.</param>
/// <param name="TokenChars">The character classes a token consists of (<c>letter</c>, <c>digit</c>, <c>whitespace</c>, <c>punctuation</c>, <c>symbol</c>, <c>custom</c>); text is split on any other character. Omitted: keep everything.</param>
internal sealed record EdgeNGramTokenizerDefinition(int MinGram = 1, int MaxGram = 2, IReadOnlyList<string>? TokenChars = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "edge_ngram",
			["min_gram"] = MinGram,
			["max_gram"] = MaxGram
		};

		if (TokenChars is { Count: > 0 })
			obj["token_chars"] = new JsonArray(TokenChars.Select(tc => JsonValue.Create(tc)).ToArray());

		return obj;
	}
}

/// <summary>An ngram tokenizer definition.</summary>
/// <param name="MinGram">The shortest gram to emit. Elasticsearch defaults to 1.</param>
/// <param name="MaxGram">The longest gram to emit. Elasticsearch defaults to 2.</param>
/// <param name="TokenChars">The character classes a token consists of (<c>letter</c>, <c>digit</c>, <c>whitespace</c>, <c>punctuation</c>, <c>symbol</c>, <c>custom</c>); text is split on any other character. Omitted: keep everything.</param>
internal sealed record NGramTokenizerDefinition(int MinGram = 1, int MaxGram = 2, IReadOnlyList<string>? TokenChars = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "ngram",
			["min_gram"] = MinGram,
			["max_gram"] = MaxGram
		};

		if (TokenChars is { Count: > 0 })
			obj["token_chars"] = new JsonArray(TokenChars.Select(tc => JsonValue.Create(tc)).ToArray());

		return obj;
	}
}

/// <summary>A path_hierarchy tokenizer definition.</summary>
/// <param name="Delimiter">The character that separates the path elements. Elasticsearch defaults to <c>/</c>.</param>
/// <param name="Replacement">The character that replaces the delimiter in the emitted tokens. Null: the delimiter itself.</param>
/// <param name="Skip">The number of leading path elements to leave out of the tokens.</param>
/// <param name="Reverse">When true, emit the tokens from the end of the path (<c>b/c</c>, <c>c</c>) instead of the start.</param>
internal sealed record PathHierarchyTokenizerDefinition(
	char Delimiter = '/',
	char? Replacement = null,
	int Skip = 0,
	bool Reverse = false
) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "path_hierarchy",
			["delimiter"] = Delimiter.ToString()
		};

		if (Replacement.HasValue)
			obj["replacement"] = Replacement.Value.ToString();

		if (Skip != 0)
			obj["skip"] = Skip;

		if (Reverse)
			obj["reverse"] = true;

		return obj;
	}
}

/// <summary>A UAX URL email tokenizer definition.</summary>
/// <param name="MaxTokenLength">The longest token kept; a longer token is split at this length. Elasticsearch defaults to 255.</param>
internal sealed record UaxUrlEmailTokenizerDefinition(int? MaxTokenLength = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "uax_url_email"
		};

		if (MaxTokenLength.HasValue)
			obj["max_token_length"] = MaxTokenLength.Value;

		return obj;
	}
}

/// <summary>A keyword tokenizer definition.</summary>
/// <param name="BufferSize">The read buffer size in characters. Elasticsearch defaults to 256; there is rarely a reason to change it.</param>
internal sealed record KeywordTokenizerDefinition(int? BufferSize = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "keyword"
		};

		if (BufferSize.HasValue)
			obj["buffer_size"] = BufferSize.Value;

		return obj;
	}
}

/// <summary>A standard tokenizer definition.</summary>
/// <param name="MaxTokenLength">The longest token kept; a longer token is split at this length. Elasticsearch defaults to 255 when omitted.</param>
internal sealed record StandardTokenizerDefinition(int? MaxTokenLength = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "standard"
		};

		if (MaxTokenLength.HasValue)
			obj["max_token_length"] = MaxTokenLength.Value;

		return obj;
	}
}

/// <summary>A whitespace tokenizer definition.</summary>
/// <param name="MaxTokenLength">The longest token kept; a longer token is split at this length. Elasticsearch defaults to 255 when omitted.</param>
internal sealed record WhitespaceTokenizerDefinition(int? MaxTokenLength = null) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "whitespace"
		};

		if (MaxTokenLength.HasValue)
			obj["max_token_length"] = MaxTokenLength.Value;

		return obj;
	}
}

/// <summary>A simple pattern tokenizer definition.</summary>
/// <param name="Pattern">A Lucene regular expression that matches the tokens (not the separators); faster than the pattern tokenizer but with less syntax.</param>
internal sealed record SimplePatternTokenizerDefinition(string Pattern) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "simple_pattern",
			["pattern"] = Pattern
		};
}

/// <summary>A simple pattern split tokenizer definition.</summary>
/// <param name="Pattern">A Lucene regular expression that matches the separators between tokens; faster than the pattern tokenizer but with less syntax.</param>
internal sealed record SimplePatternSplitTokenizerDefinition(string Pattern) : ITokenizerDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "simple_pattern_split",
			["pattern"] = Pattern
		};
}
