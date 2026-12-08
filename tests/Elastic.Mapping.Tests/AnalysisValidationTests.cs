// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Mapping.Analysis;
using Elastic.Mapping.Analysis.Builders;

namespace Elastic.Mapping.Tests;

public class AnalysisValidationTests
{
	public static IEnumerable<Func<(string Case, Func<TokenFilterBuilder, TokenFilterBuilder> Filter, string Message)>> InvalidFilters()
	{
		yield return () => ("keep_words", t => t.KeepWords(), "keep_words, keep_words_path");
		yield return () => ("common_grams", t => t.CommonGrams(), "common_words, common_words_path");
		yield return () => ("elision", t => t.Elision(), "articles, articles_path");
		yield return () => ("stemmer_override", t => t.StemmerOverride(), "rules, rules_path");
		yield return () => ("synonym", t => t.Synonym(), "synonyms, synonyms_path, synonyms_set");
		yield return () => ("synonym_graph", t => t.SynonymGraph(), "synonyms, synonyms_path, synonyms_set");
		yield return () => ("synonym_empty_list", t => t.Synonym().Synonyms(), "synonyms, synonyms_path, synonyms_set");
		yield return () => ("keep_types", t => t.KeepTypes(), "types is required");
		yield return () => ("pattern_capture", t => t.PatternCapture(), "patterns is required");
		yield return () => ("multiplexer", t => t.Multiplexer(), "filters is required");
		yield return () => ("edge_ngram_max_below_min", t => t.EdgeNGram().MinGram(3).MaxGram(2), "max_gram (2) must not be less than min_gram (3)");
		yield return () => ("ngram_min_zero", t => t.NGram().MinGram(0), "min_gram must be at least 1");
		yield return () => ("shingle_min_one", t => t.Shingle().MinShingleSize(1), "min_shingle_size must be at least 2");
		yield return () => ("shingle_max_below_min", t => t.Shingle().MinShingleSize(3).MaxShingleSize(2), "max_shingle_size (2) must not be less than min_shingle_size (3)");
	}

	[Test]
	[MethodDataSource(nameof(InvalidFilters))]
	public void TokenFilter_MissingRequiredParameter_ThrowsAtBuild(string @case, Func<TokenFilterBuilder, TokenFilterBuilder> filter, string message)
	{
		_ = @case;
		var builder = new AnalysisBuilder().TokenFilter("my_filter", filter);

		ArgumentException? ex = null;
		try { _ = builder.Build(); }
		catch (ArgumentException e) { ex = e; }

		ex.Should().NotBeNull();
		ex!.Message.Should().Contain("'my_filter'").And.Contain(message);
	}

	[Test]
	public void ValidFilters_Build()
	{
		var settings = new AnalysisBuilder()
			.TokenFilter("keep", t => t.KeepWords().KeepWords("a", "b"))
			.TokenFilter("keep_path", t => t.KeepWords().KeepWordsPath("analysis/keep.txt"))
			.TokenFilter("syn", t => t.SynonymGraph().SynonymsSet("my-set"))
			.TokenFilter("edge", t => t.EdgeNGram().MinGram(2).MaxGram(2))
			.TokenFilter("shingle", t => t.Shingle())
			.TokenFilter("elision", t => t.Elision().Articles("l", "d"))
			.Build();

		settings.TokenFilters.Count.Should().Be(6);
	}

	[Test]
	public void Tokenizer_NGramMaxBelowMin_ThrowsAtBuild()
	{
		var builder = new AnalysisBuilder().Tokenizer("grams", t => t.NGram().MinGram(3).MaxGram(1));

		ArgumentException? ex = null;
		try { _ = builder.Build(); }
		catch (ArgumentException e) { ex = e; }

		ex.Should().NotBeNull();
		ex!.Message.Should().Contain("tokenizer 'grams'");
	}
}
