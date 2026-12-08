// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Analysis.Definitions;

/// <summary>Marker interface for token filter definitions.</summary>
public interface ITokenFilterDefinition
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	JsonObject ToJson();
}

/// <summary>An edge_ngram token filter definition.</summary>
/// <param name="MinGram">The shortest gram to emit. Elasticsearch defaults to 1.</param>
/// <param name="MaxGram">The longest gram to emit. Elasticsearch defaults to 2.</param>
/// <param name="PreserveOriginal">Also emit the original token next to the generated ones.</param>
/// <param name="Side">Which edge the grams are cut from: <c>front</c> (the default) or <c>back</c>. Deprecated by Elasticsearch in 8.16, which still accepts it.</param>
internal sealed record EdgeNGramFilterDefinition(
	int MinGram = 1,
	int MaxGram = 2,
	bool PreserveOriginal = false,
	string Side = "front"
) : ITokenFilterDefinition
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

		if (PreserveOriginal)
			obj["preserve_original"] = true;

		if (Side != "front")
			obj["side"] = Side;

		return obj;
	}
}

/// <summary>A stop token filter definition.</summary>
/// <param name="Stopwords">A predefined list such as <c>_english_</c> (see <see cref="BuiltInAnalysis.StopWords"/>). Used when <c>StopwordsList</c> is not set; Elasticsearch defaults to <c>_english_</c>.</param>
/// <param name="StopwordsList">The stop words themselves. Takes precedence over <c>Stopwords</c>.</param>
/// <param name="IgnoreCase">When true, match stop words regardless of case.</param>
/// <param name="RemoveTrailing">When false, the last token is kept even when it is a stop word (useful for completion suggesters). Elasticsearch defaults to true.</param>
internal sealed record StopFilterDefinition(
	string? Stopwords = null,
	IReadOnlyList<string>? StopwordsList = null,
	bool IgnoreCase = false,
	bool RemoveTrailing = true
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "stop"
		};

		if (Stopwords != null)
			obj["stopwords"] = Stopwords;
		else if (StopwordsList is { Count: > 0 })
			obj["stopwords"] = new JsonArray(StopwordsList.Select(s => JsonValue.Create(s)).ToArray());

		if (IgnoreCase)
			obj["ignore_case"] = true;

		if (!RemoveTrailing)
			obj["remove_trailing"] = false;

		return obj;
	}
}

/// <summary>A stemmer token filter definition.</summary>
/// <param name="Language">The stemming algorithm (see <see cref="BuiltInAnalysis.StemmerLanguages"/>), such as <c>english</c> or <c>light_german</c>.</param>
internal sealed record StemmerFilterDefinition(string Language) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "stemmer",
			["language"] = Language
		};
}

/// <summary>A shingle token filter definition.</summary>
/// <param name="MinShingleSize">The smallest number of tokens joined into a shingle. Elasticsearch defaults to 2.</param>
/// <param name="MaxShingleSize">The largest number of tokens joined into a shingle. Elasticsearch defaults to 2.</param>
/// <param name="OutputUnigrams">Whether the single tokens are emitted next to the shingles.</param>
/// <param name="OutputUnigramsIfNoShingles">Emit the single tokens only when no shingle could be built (for example for a one-word input). Overrides <c>OutputUnigrams</c> when true.</param>
/// <param name="TokenSeparator">The string that joins the tokens of a shingle. Elasticsearch defaults to a space.</param>
/// <param name="FillerToken">The token inserted where a stop word was removed. Null: the Elasticsearch default (<c>_</c>).</param>
internal sealed record ShingleFilterDefinition(
	int MinShingleSize = 2,
	int MaxShingleSize = 2,
	bool OutputUnigrams = true,
	bool OutputUnigramsIfNoShingles = false,
	string TokenSeparator = " ",
	string? FillerToken = null
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "shingle",
			["min_shingle_size"] = MinShingleSize,
			["max_shingle_size"] = MaxShingleSize
		};

		if (!OutputUnigrams)
			obj["output_unigrams"] = false;

		if (OutputUnigramsIfNoShingles)
			obj["output_unigrams_if_no_shingles"] = true;

		if (TokenSeparator != " ")
			obj["token_separator"] = TokenSeparator;

		if (FillerToken != null)
			obj["filler_token"] = FillerToken;

		return obj;
	}
}

/// <summary>A word_delimiter_graph token filter definition.</summary>
/// <param name="PreserveOriginal">Also emit the original token next to the generated ones.</param>
/// <param name="SplitOnCaseChange">Split at lower-to-upper case changes (<c>PowerShot</c> becomes <c>Power</c>, <c>Shot</c>).</param>
/// <param name="SplitOnNumerics">Split between letters and digits (<c>j2se</c> becomes <c>j</c>, <c>2</c>, <c>se</c>).</param>
/// <param name="GenerateWordParts">Emit the alphabetic parts (<c>Power</c>, <c>Shot</c>).</param>
/// <param name="GenerateNumberParts">Emit the numeric parts.</param>
/// <param name="CatenateWords">Also emit the alphabetic parts joined (<c>wi-fi</c> becomes <c>wifi</c>).</param>
/// <param name="CatenateNumbers">Also emit the numeric parts joined.</param>
/// <param name="CatenateAll">Also emit all parts, alphabetic and numeric, joined.</param>
/// <param name="StemEnglishPossessive">Remove a trailing <c>'s</c> from each part.</param>
/// <param name="ProtectedWords">Words that are never split.</param>
/// <param name="TypeTable">Rules that remap characters to a type (<c>$ =&gt; DIGIT</c>) and so change where the filter splits.</param>
internal sealed record WordDelimiterGraphFilterDefinition(
	bool PreserveOriginal = false,
	bool SplitOnCaseChange = true,
	bool SplitOnNumerics = true,
	bool GenerateWordParts = true,
	bool GenerateNumberParts = true,
	bool CatenateWords = false,
	bool CatenateNumbers = false,
	bool CatenateAll = false,
	bool StemEnglishPossessive = true,
	IReadOnlyList<string>? ProtectedWords = null,
	IReadOnlyList<string>? TypeTable = null
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "word_delimiter_graph"
		};

		if (PreserveOriginal)
			obj["preserve_original"] = true;

		if (!SplitOnCaseChange)
			obj["split_on_case_change"] = false;

		if (!SplitOnNumerics)
			obj["split_on_numerics"] = false;

		if (!GenerateWordParts)
			obj["generate_word_parts"] = false;

		if (!GenerateNumberParts)
			obj["generate_number_parts"] = false;

		if (CatenateWords)
			obj["catenate_words"] = true;

		if (CatenateNumbers)
			obj["catenate_numbers"] = true;

		if (CatenateAll)
			obj["catenate_all"] = true;

		if (!StemEnglishPossessive)
			obj["stem_english_possessive"] = false;

		if (ProtectedWords is { Count: > 0 })
			obj["protected_words"] = new JsonArray(ProtectedWords.Select(w => JsonValue.Create(w)).ToArray());

		if (TypeTable is { Count: > 0 })
			obj["type_table"] = new JsonArray(TypeTable.Select(t => JsonValue.Create(t)).ToArray());

		return obj;
	}
}

/// <summary>A pattern_capture token filter definition.</summary>
/// <param name="Patterns">Java regular expressions; every capture group of every match becomes a token.</param>
/// <param name="PreserveOriginal">Also emit the original token. Elasticsearch defaults to true.</param>
internal sealed record PatternCaptureFilterDefinition(IReadOnlyList<string> Patterns, bool PreserveOriginal = true) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "pattern_capture",
			["patterns"] = new JsonArray(Patterns.Select(p => JsonValue.Create(p)).ToArray())
		};

		if (!PreserveOriginal)
			obj["preserve_original"] = false;

		return obj;
	}
}

/// <summary>A pattern_replace token filter definition.</summary>
/// <param name="Pattern">The Java regular expression whose matches in a token are replaced.</param>
/// <param name="Replacement">The replacement text; it can refer to capture groups as <c>$1</c>. Null removes the match.</param>
/// <param name="Flags">Java regular expression flags, separated by <c>|</c> (for example <c>CASE_INSENSITIVE|COMMENTS</c>). Omitted when null.</param>
/// <param name="All">When true, replace every match in the token; when false, only the first.</param>
internal sealed record PatternReplaceFilterDefinition(
	string Pattern,
	string? Replacement = null,
	string? Flags = null,
	bool All = true
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "pattern_replace",
			["pattern"] = Pattern
		};

		if (Replacement != null)
			obj["replacement"] = Replacement;

		if (Flags != null)
			obj["flags"] = Flags;

		if (!All)
			obj["all"] = false;

		return obj;
	}
}

/// <summary>A synonym token filter definition.</summary>
/// <param name="Synonyms">Inline synonym rules in Solr format (<c>a, b</c> or <c>a =&gt; b</c>).</param>
/// <param name="SynonymsPath">Path of a synonym file, relative to the Elasticsearch config directory.</param>
/// <param name="SynonymsSet">The ID of a synonyms set managed through the synonyms API.</param>
/// <param name="Expand">When true, a comma-separated rule maps every term to all the others; when false, to the first term.</param>
/// <param name="Lenient">When true, rules that fail to parse are ignored instead of failing the index.</param>
/// <param name="Updateable">When true, the filter can be reloaded with the reload search analyzers API; it is then only usable at search time.</param>
internal sealed record SynonymFilterDefinition(
	IReadOnlyList<string>? Synonyms = null,
	string? SynonymsPath = null,
	string? SynonymsSet = null,
	bool Expand = true,
	bool Lenient = false,
	bool? Updateable = null
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "synonym"
		};

		if (Synonyms is { Count: > 0 })
			obj["synonyms"] = new JsonArray(Synonyms.Select(s => JsonValue.Create(s)).ToArray());

		if (SynonymsPath != null)
			obj["synonyms_path"] = SynonymsPath;

		if (SynonymsSet != null)
			obj["synonyms_set"] = SynonymsSet;

		if (!Expand)
			obj["expand"] = false;

		if (Lenient)
			obj["lenient"] = true;

		if (Updateable == true)
			obj["updateable"] = true;

		return obj;
	}
}

/// <summary>A synonym_graph token filter definition.</summary>
/// <param name="Synonyms">Inline synonym rules in Solr format (<c>a, b</c> or <c>a =&gt; b</c>).</param>
/// <param name="SynonymsPath">Path of a synonym file, relative to the Elasticsearch config directory.</param>
/// <param name="SynonymsSet">The ID of a synonyms set managed through the synonyms API.</param>
/// <param name="Expand">When true, a comma-separated rule maps every term to all the others; when false, to the first term.</param>
/// <param name="Lenient">When true, rules that fail to parse are ignored instead of failing the index.</param>
/// <param name="Updateable">When true, the filter can be reloaded with the reload search analyzers API; it is then only usable at search time.</param>
internal sealed record SynonymGraphFilterDefinition(
	IReadOnlyList<string>? Synonyms = null,
	string? SynonymsPath = null,
	string? SynonymsSet = null,
	bool Expand = true,
	bool Lenient = false,
	bool? Updateable = null
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "synonym_graph"
		};

		if (Synonyms is { Count: > 0 })
			obj["synonyms"] = new JsonArray(Synonyms.Select(s => JsonValue.Create(s)).ToArray());

		if (SynonymsPath != null)
			obj["synonyms_path"] = SynonymsPath;

		if (SynonymsSet != null)
			obj["synonyms_set"] = SynonymsSet;

		if (!Expand)
			obj["expand"] = false;

		if (Lenient)
			obj["lenient"] = true;

		if (Updateable == true)
			obj["updateable"] = true;

		return obj;
	}
}

/// <summary>A stemmer_override token filter definition — applies curated stemming exceptions ahead of a stemmer.</summary>
/// <param name="Rules">Inline rules in the form <c>word, word =&gt; stem</c>; they win over the stemmer that follows.</param>
/// <param name="RulesPath">Path of a file with the rules, relative to the Elasticsearch config directory.</param>
internal sealed record StemmerOverrideFilterDefinition(IReadOnlyList<string>? Rules = null, string? RulesPath = null) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "stemmer_override"
		};

		if (Rules is { Count: > 0 })
			obj["rules"] = new JsonArray(Rules.Select(s => JsonValue.Create(s)).ToArray());

		if (RulesPath != null)
			obj["rules_path"] = RulesPath;

		return obj;
	}
}

/// <summary>A lowercase token filter definition.</summary>
/// <param name="Language">A language with its own lowercasing rules: <c>greek</c>, <c>irish</c> or <c>turkish</c>. Null: the default Lucene rules.</param>
internal sealed record LowercaseFilterDefinition(string? Language = null) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "lowercase"
		};

		if (Language != null)
			obj["language"] = Language;

		return obj;
	}
}

/// <summary>An uppercase token filter definition.</summary>
internal sealed record UppercaseFilterDefinition : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "uppercase"
		};
}

/// <summary>An asciifolding token filter definition.</summary>
/// <param name="PreserveOriginal">Also emit the original, unfolded token. Elasticsearch defaults to false.</param>
internal sealed record AsciiFoldingFilterDefinition(bool PreserveOriginal = false) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "asciifolding"
		};

		if (PreserveOriginal)
			obj["preserve_original"] = true;

		return obj;
	}
}

/// <summary>A trim token filter definition.</summary>
internal sealed record TrimFilterDefinition : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "trim"
		};
}

/// <summary>A truncate token filter definition.</summary>
/// <param name="Length">The length tokens are cut to. Elasticsearch defaults to 10.</param>
internal sealed record TruncateFilterDefinition(int Length = 10) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "truncate",
			["length"] = Length
		};
}

/// <summary>A unique token filter definition.</summary>
/// <param name="OnlyOnSamePosition">When true, remove only duplicates at the same position; when false, all duplicates.</param>
internal sealed record UniqueFilterDefinition(bool OnlyOnSamePosition = false) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "unique"
		};

		if (OnlyOnSamePosition)
			obj["only_on_same_position"] = true;

		return obj;
	}
}

/// <summary>A length token filter definition.</summary>
/// <param name="Min">The shortest token kept.</param>
/// <param name="Max">The longest token kept.</param>
internal sealed record LengthFilterDefinition(int Min = 0, int Max = int.MaxValue) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "length"
		};

		if (Min > 0)
			obj["min"] = Min;

		if (Max < int.MaxValue)
			obj["max"] = Max;

		return obj;
	}
}

/// <summary>An ngram token filter definition.</summary>
/// <param name="MinGram">The shortest gram to emit. Elasticsearch defaults to 1.</param>
/// <param name="MaxGram">The longest gram to emit. Elasticsearch defaults to 2.</param>
/// <param name="PreserveOriginal">Also emit the original token. Elasticsearch defaults to false.</param>
internal sealed record NGramFilterDefinition(int MinGram = 1, int MaxGram = 2, bool PreserveOriginal = false) : ITokenFilterDefinition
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

		if (PreserveOriginal)
			obj["preserve_original"] = true;

		return obj;
	}
}

/// <summary>A reverse token filter definition.</summary>
internal sealed record ReverseFilterDefinition : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "reverse"
		};
}

/// <summary>An elision token filter definition.</summary>
/// <param name="Articles">The elided articles to remove, without the apostrophe (<c>l</c>, <c>d</c>).</param>
/// <param name="ArticlesPath">Path of a file with the articles, relative to the Elasticsearch config directory.</param>
/// <param name="ArticlesCase">When true, match the articles case-sensitively.</param>
internal sealed record ElisionFilterDefinition(
	IReadOnlyList<string>? Articles = null,
	string? ArticlesPath = null,
	bool ArticlesCase = false
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "elision"
		};

		if (Articles is { Count: > 0 })
			obj["articles"] = new JsonArray(Articles.Select(a => JsonValue.Create(a)).ToArray());

		if (ArticlesPath != null)
			obj["articles_path"] = ArticlesPath;

		if (ArticlesCase)
			obj["articles_case"] = true;

		return obj;
	}
}

/// <summary>A snowball token filter definition.</summary>
/// <param name="Language">The Snowball language, such as <c>English</c> or <c>German2</c>. The filter is deprecated in Elasticsearch; prefer the stemmer filter.</param>
internal sealed record SnowballFilterDefinition(string Language) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "snowball",
			["language"] = Language
		};
}

/// <summary>A kstem token filter definition.</summary>
internal sealed record KStemFilterDefinition : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "kstem"
		};
}

/// <summary>A porter_stem token filter definition.</summary>
internal sealed record PorterStemFilterDefinition : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "porter_stem"
		};
}

/// <summary>A keep_words token filter definition.</summary>
/// <param name="KeepWords">The only words that are kept.</param>
/// <param name="KeepWordsPath">Path of a file with the words, relative to the Elasticsearch config directory.</param>
/// <param name="KeepWordsCase">When true, match the words case-sensitively.</param>
internal sealed record KeepWordsFilterDefinition(
	IReadOnlyList<string>? KeepWords = null,
	string? KeepWordsPath = null,
	bool KeepWordsCase = false
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "keep"
		};

		if (KeepWords is { Count: > 0 })
			obj["keep_words"] = new JsonArray(KeepWords.Select(w => JsonValue.Create(w)).ToArray());

		if (KeepWordsPath != null)
			obj["keep_words_path"] = KeepWordsPath;

		if (KeepWordsCase)
			obj["keep_words_case"] = true;

		return obj;
	}
}

/// <summary>A keep_types token filter definition.</summary>
/// <param name="Types">The token types to keep or drop, such as <c>&lt;NUM&gt;</c> or <c>&lt;ALPHANUM&gt;</c>.</param>
/// <param name="Mode"><c>include</c> keeps only tokens of these types; <c>exclude</c> drops them.</param>
internal sealed record KeepTypesFilterDefinition(IReadOnlyList<string> Types, string Mode = "include") : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "keep_types",
			["types"] = new JsonArray(Types.Select(t => JsonValue.Create(t)).ToArray())
		};

		if (Mode != "include")
			obj["mode"] = Mode;

		return obj;
	}
}

/// <summary>A multiplexer token filter definition.</summary>
/// <param name="Filters">Comma-separated filter chains; every token passes through each chain, and the results are emitted at the same position.</param>
/// <param name="PreserveOriginal">Also emit the original token. Elasticsearch defaults to true.</param>
internal sealed record MultiplexerFilterDefinition(IReadOnlyList<string> Filters, bool PreserveOriginal = true) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "multiplexer",
			["filters"] = new JsonArray(Filters.Select(f => JsonValue.Create(f)).ToArray())
		};

		if (!PreserveOriginal)
			obj["preserve_original"] = false;

		return obj;
	}
}

/// <summary>A condition token filter definition.</summary>
/// <param name="Filter">The token filters applied to a token when the script is true.</param>
/// <param name="Script">A Painless predicate script; the filters apply when it returns true.</param>
internal sealed record ConditionFilterDefinition(IReadOnlyList<string> Filter, string Script) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "condition",
			["filter"] = new JsonArray(Filter.Select(f => JsonValue.Create(f)).ToArray()),
			["script"] = new JsonObject
			{
				["source"] = Script
			}
		};
}

/// <summary>A predicate_token_filter token filter definition.</summary>
/// <param name="Script">A Painless predicate script; tokens for which it returns false are removed.</param>
internal sealed record PredicateTokenFilterDefinition(string Script) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = "predicate_token_filter",
			["script"] = new JsonObject
			{
				["source"] = Script
			}
		};
}

/// <summary>A hunspell token filter definition.</summary>
/// <param name="Locale">The dictionary locale (such as <c>en_US</c>), as installed in the Elasticsearch hunspell directory.</param>
/// <param name="Dedup">When true, remove duplicate stems. Elasticsearch defaults to true.</param>
/// <param name="LongestOnly">When true, keep only the longest stem. Elasticsearch defaults to false.</param>
internal sealed record HunspellFilterDefinition(string Locale, bool Dedup = true, bool LongestOnly = false) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "hunspell",
			["locale"] = Locale
		};

		if (!Dedup)
			obj["dedup"] = false;

		if (LongestOnly)
			obj["longest_only"] = true;

		return obj;
	}
}

/// <summary>A common_grams token filter definition.</summary>
/// <param name="CommonWords">The common words to build bigrams with.</param>
/// <param name="CommonWordsPath">Path of a file with the common words, relative to the Elasticsearch config directory.</param>
/// <param name="IgnoreCase">When true, match the common words regardless of case.</param>
/// <param name="QueryMode">Sent as <c>query_mode</c>; <c>"true"</c> makes the filter keep only the bigrams, which is what a search-time analyzer wants. Null leaves the Elasticsearch default (<c>false</c>).</param>
internal sealed record CommonGramsFilterDefinition(
	IReadOnlyList<string>? CommonWords = null,
	string? CommonWordsPath = null,
	bool IgnoreCase = false,
	string? QueryMode = null
) : ITokenFilterDefinition
{
	/// <inheritdoc/>
	public JsonObject ToJson()
	{
		var obj = new JsonObject
		{
			["type"] = "common_grams"
		};

		if (CommonWords is { Count: > 0 })
			obj["common_words"] = new JsonArray(CommonWords.Select(w => JsonValue.Create(w)).ToArray());

		if (CommonWordsPath != null)
			obj["common_words_path"] = CommonWordsPath;

		if (IgnoreCase)
			obj["ignore_case"] = true;

		if (QueryMode != null)
			obj["query_mode"] = QueryMode;

		return obj;
	}
}
