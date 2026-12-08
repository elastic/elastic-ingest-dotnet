// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Mapping.Analysis.Definitions;

namespace Elastic.Mapping.Analysis;

/// <summary>
/// Checks, when <see cref="AnalysisBuilder.Build"/> runs, the parameters Elasticsearch requires, so that a
/// definition that cannot work fails at once and names the component, and not as a 400 when the index is created.
/// The required parameters are the ones the Elasticsearch 9.x reference marks as required.
/// </summary>
internal static class AnalysisValidator
{
	internal static void TokenFilter(string name, ITokenFilterDefinition definition)
	{
		switch (definition)
		{
			case KeepWordsFilterDefinition d:
				OneOf(name, "keep", ("keep_words", d.KeepWords), ("keep_words_path", d.KeepWordsPath));
				break;
			case CommonGramsFilterDefinition d:
				OneOf(name, "common_grams", ("common_words", d.CommonWords), ("common_words_path", d.CommonWordsPath));
				break;
			case ElisionFilterDefinition d:
				OneOf(name, "elision", ("articles", d.Articles), ("articles_path", d.ArticlesPath));
				break;
			case StemmerOverrideFilterDefinition d:
				OneOf(name, "stemmer_override", ("rules", d.Rules), ("rules_path", d.RulesPath));
				break;
			case SynonymFilterDefinition d:
				OneOf(name, "synonym", ("synonyms", d.Synonyms), ("synonyms_path", d.SynonymsPath), ("synonyms_set", d.SynonymsSet));
				break;
			case SynonymGraphFilterDefinition d:
				OneOf(name, "synonym_graph", ("synonyms", d.Synonyms), ("synonyms_path", d.SynonymsPath), ("synonyms_set", d.SynonymsSet));
				break;
			case StemmerFilterDefinition d:
				Required(name, "stemmer", "language", d.Language);
				break;
			case SnowballFilterDefinition d:
				Required(name, "snowball", "language", d.Language);
				break;
			case HunspellFilterDefinition d:
				Required(name, "hunspell", "locale", d.Locale);
				break;
			case PatternCaptureFilterDefinition d:
				Required(name, "pattern_capture", "patterns", d.Patterns);
				break;
			case PatternReplaceFilterDefinition d:
				Required(name, "pattern_replace", "pattern", d.Pattern);
				break;
			case KeepTypesFilterDefinition d:
				Required(name, "keep_types", "types", d.Types);
				break;
			case MultiplexerFilterDefinition d:
				Required(name, "multiplexer", "filters", d.Filters);
				break;
			case ConditionFilterDefinition d:
				Required(name, "condition", "filter", d.Filter);
				Required(name, "condition", "script", d.Script);
				break;
			case PredicateTokenFilterDefinition d:
				Required(name, "predicate_token_filter", "script", d.Script);
				break;
			case EdgeNGramFilterDefinition d:
				Range(name, "edge_ngram", "min_gram", d.MinGram, "max_gram", d.MaxGram, 1);
				break;
			case NGramFilterDefinition d:
				Range(name, "ngram", "min_gram", d.MinGram, "max_gram", d.MaxGram, 1);
				break;
			case ShingleFilterDefinition d:
				Range(name, "shingle", "min_shingle_size", d.MinShingleSize, "max_shingle_size", d.MaxShingleSize, 2);
				break;
			case TruncateFilterDefinition d when d.Length < 1:
				throw Invalid("token filter", name, "truncate", $"length must be at least 1, not {d.Length}.");
			case LengthFilterDefinition d when d.Min > d.Max:
				throw Invalid("token filter", name, "length", $"min ({d.Min}) must not be greater than max ({d.Max}).");
		}
	}

	internal static void Tokenizer(string name, ITokenizerDefinition definition)
	{
		switch (definition)
		{
			case EdgeNGramTokenizerDefinition d:
				Range(name, "edge_ngram", "min_gram", d.MinGram, "max_gram", d.MaxGram, 1, "tokenizer");
				break;
			case NGramTokenizerDefinition d:
				Range(name, "ngram", "min_gram", d.MinGram, "max_gram", d.MaxGram, 1, "tokenizer");
				break;
			case PatternTokenizerDefinition d:
				Required(name, "pattern", "pattern", d.Pattern, "tokenizer");
				break;
			case CharGroupTokenizerDefinition d:
				Required(name, "char_group", "tokenize_on_chars", d.TokenizeOnChars, "tokenizer");
				break;
			case SimplePatternTokenizerDefinition d:
				Required(name, "simple_pattern", "pattern", d.Pattern, "tokenizer");
				break;
			case SimplePatternSplitTokenizerDefinition d:
				Required(name, "simple_pattern_split", "pattern", d.Pattern, "tokenizer");
				break;
		}
	}

	internal static void CharFilter(string name, ICharFilterDefinition definition)
	{
		switch (definition)
		{
			case PatternReplaceCharFilterDefinition d:
				Required(name, "pattern_replace", "pattern", d.Pattern, "char filter");
				break;
			case MappingCharFilterDefinition d:
				OneOf(name, "mapping", ("mappings", d.Mappings), ("mappings_path", d.MappingsPath), "char filter");
				break;
		}
	}

	internal static void Analyzer(string name, IAnalyzerDefinition definition)
	{
		switch (definition)
		{
			case CustomAnalyzerDefinition d:
				Required(name, "custom", "tokenizer", d.Tokenizer, "analyzer");
				break;
			case PatternAnalyzerDefinition d:
				Required(name, "pattern", "pattern", d.Pattern, "analyzer");
				break;
			case LanguageAnalyzerDefinition d:
				Required(name, "language", "language", d.Language, "analyzer");
				break;
		}
	}

	private static void Range(string name, string type, string minName, int min, string maxName, int max, int lowest, string kind = "token filter")
	{
		if (min < lowest)
			throw Invalid(kind, name, type, $"{minName} must be at least {lowest}, not {min}.");
		if (max < min)
			throw Invalid(kind, name, type, $"{maxName} ({max}) must not be less than {minName} ({min}).");
	}

	private static void Required(string name, string type, string parameter, string? value, string kind = "token filter")
	{
		if (string.IsNullOrWhiteSpace(value))
			throw Invalid(kind, name, type, $"{parameter} is required.");
	}

	private static void Required(string name, string type, string parameter, IReadOnlyList<string>? value, string kind = "token filter")
	{
		if (value is not { Count: > 0 })
			throw Invalid(kind, name, type, $"{parameter} is required and must not be empty.");
	}

	private static void OneOf(string name, string type, params (string Parameter, object? Value)[] options) => OneOf(name, type, options, "token filter");

	private static void OneOf(string name, string type, (string Parameter, object? Value) first, (string Parameter, object? Value) second, string kind) =>
		OneOf(
			name,
			type,
			[
				first,
				second
			],
			kind
		);

	private static void OneOf(string name, string type, (string Parameter, object? Value)[] options, string kind)
	{
		foreach (var (_, value) in options)
		{
			if (
				value switch
				{
					string s => !string.IsNullOrWhiteSpace(s),
					IReadOnlyList<string> l => l.Count > 0,
					_ => false
				}
			)
				return;
		}

		throw Invalid(kind, name, type, $"one of {string.Join(", ", options.Select(o => o.Parameter))} is required.");
	}

	private static ArgumentException Invalid(string kind, string name, string type, string problem) =>
		new($"The {kind} '{name}' ({type}) is not valid: {problem}", nameof(name));
}
