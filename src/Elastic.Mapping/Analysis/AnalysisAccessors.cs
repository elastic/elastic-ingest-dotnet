// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping.Analysis;

/// <summary>Base class providing access to built-in Elasticsearch analyzers.</summary>
public class AnalyzersAccessor
{
	/// <summary>Standard analyzer - default for text fields.</summary>
	public string Standard => BuiltInAnalysis.Analyzers.Standard;
	/// <summary>Simple analyzer - divides text at non-letter characters.</summary>
	public string Simple => BuiltInAnalysis.Analyzers.Simple;
	/// <summary>Whitespace analyzer - divides text at whitespace.</summary>
	public string Whitespace => BuiltInAnalysis.Analyzers.Whitespace;
	/// <summary>Stop analyzer - simple analyzer with stop word removal.</summary>
	public string Stop => BuiltInAnalysis.Analyzers.Stop;
	/// <summary>Keyword analyzer - noop analyzer that returns the entire input as a single token.</summary>
	public string Keyword => BuiltInAnalysis.Analyzers.Keyword;
	/// <summary>Pattern analyzer - uses a regular expression to split text into terms.</summary>
	public string Pattern => BuiltInAnalysis.Analyzers.Pattern;
	/// <summary>Fingerprint analyzer - creates a fingerprint for duplicate detection.</summary>
	public string Fingerprint => BuiltInAnalysis.Analyzers.Fingerprint;

	/// <summary>Language-specific analyzers.</summary>
	public LanguageAnalyzers Language { get; } = new();

	/// <summary>Language-specific analyzers.</summary>
	public class LanguageAnalyzers
	{
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Arabic"/>
		public string Arabic => BuiltInAnalysis.Analyzers.Language.Arabic;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Armenian"/>
		public string Armenian => BuiltInAnalysis.Analyzers.Language.Armenian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Basque"/>
		public string Basque => BuiltInAnalysis.Analyzers.Language.Basque;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Bengali"/>
		public string Bengali => BuiltInAnalysis.Analyzers.Language.Bengali;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Brazilian"/>
		public string Brazilian => BuiltInAnalysis.Analyzers.Language.Brazilian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Bulgarian"/>
		public string Bulgarian => BuiltInAnalysis.Analyzers.Language.Bulgarian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Catalan"/>
		public string Catalan => BuiltInAnalysis.Analyzers.Language.Catalan;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Cjk"/>
		public string Cjk => BuiltInAnalysis.Analyzers.Language.Cjk;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Czech"/>
		public string Czech => BuiltInAnalysis.Analyzers.Language.Czech;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Danish"/>
		public string Danish => BuiltInAnalysis.Analyzers.Language.Danish;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Dutch"/>
		public string Dutch => BuiltInAnalysis.Analyzers.Language.Dutch;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.English"/>
		public string English => BuiltInAnalysis.Analyzers.Language.English;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Estonian"/>
		public string Estonian => BuiltInAnalysis.Analyzers.Language.Estonian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Finnish"/>
		public string Finnish => BuiltInAnalysis.Analyzers.Language.Finnish;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.French"/>
		public string French => BuiltInAnalysis.Analyzers.Language.French;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Galician"/>
		public string Galician => BuiltInAnalysis.Analyzers.Language.Galician;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.German"/>
		public string German => BuiltInAnalysis.Analyzers.Language.German;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Greek"/>
		public string Greek => BuiltInAnalysis.Analyzers.Language.Greek;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Hindi"/>
		public string Hindi => BuiltInAnalysis.Analyzers.Language.Hindi;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Hungarian"/>
		public string Hungarian => BuiltInAnalysis.Analyzers.Language.Hungarian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Indonesian"/>
		public string Indonesian => BuiltInAnalysis.Analyzers.Language.Indonesian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Irish"/>
		public string Irish => BuiltInAnalysis.Analyzers.Language.Irish;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Italian"/>
		public string Italian => BuiltInAnalysis.Analyzers.Language.Italian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Latvian"/>
		public string Latvian => BuiltInAnalysis.Analyzers.Language.Latvian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Lithuanian"/>
		public string Lithuanian => BuiltInAnalysis.Analyzers.Language.Lithuanian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Norwegian"/>
		public string Norwegian => BuiltInAnalysis.Analyzers.Language.Norwegian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Persian"/>
		public string Persian => BuiltInAnalysis.Analyzers.Language.Persian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Portuguese"/>
		public string Portuguese => BuiltInAnalysis.Analyzers.Language.Portuguese;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Romanian"/>
		public string Romanian => BuiltInAnalysis.Analyzers.Language.Romanian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Russian"/>
		public string Russian => BuiltInAnalysis.Analyzers.Language.Russian;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Sorani"/>
		public string Sorani => BuiltInAnalysis.Analyzers.Language.Sorani;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Spanish"/>
		public string Spanish => BuiltInAnalysis.Analyzers.Language.Spanish;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Swedish"/>
		public string Swedish => BuiltInAnalysis.Analyzers.Language.Swedish;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Thai"/>
		public string Thai => BuiltInAnalysis.Analyzers.Language.Thai;
		/// <inheritdoc cref="BuiltInAnalysis.Analyzers.Language.Turkish"/>
		public string Turkish => BuiltInAnalysis.Analyzers.Language.Turkish;
	}
}

/// <summary>Base class providing access to built-in Elasticsearch tokenizers.</summary>
public class TokenizersAccessor
{
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Standard"/>
	public string Standard => BuiltInAnalysis.Tokenizers.Standard;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Letter"/>
	public string Letter => BuiltInAnalysis.Tokenizers.Letter;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Lowercase"/>
	public string Lowercase => BuiltInAnalysis.Tokenizers.Lowercase;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Whitespace"/>
	public string Whitespace => BuiltInAnalysis.Tokenizers.Whitespace;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.UaxUrlEmail"/>
	public string UaxUrlEmail => BuiltInAnalysis.Tokenizers.UaxUrlEmail;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Classic"/>
	public string Classic => BuiltInAnalysis.Tokenizers.Classic;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Thai"/>
	public string Thai => BuiltInAnalysis.Tokenizers.Thai;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.NGram"/>
	public string NGram => BuiltInAnalysis.Tokenizers.NGram;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.EdgeNGram"/>
	public string EdgeNGram => BuiltInAnalysis.Tokenizers.EdgeNGram;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Keyword"/>
	public string Keyword => BuiltInAnalysis.Tokenizers.Keyword;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.Pattern"/>
	public string Pattern => BuiltInAnalysis.Tokenizers.Pattern;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.SimplePattern"/>
	public string SimplePattern => BuiltInAnalysis.Tokenizers.SimplePattern;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.SimplePatternSplit"/>
	public string SimplePatternSplit => BuiltInAnalysis.Tokenizers.SimplePatternSplit;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.CharGroup"/>
	public string CharGroup => BuiltInAnalysis.Tokenizers.CharGroup;
	/// <inheritdoc cref="BuiltInAnalysis.Tokenizers.PathHierarchy"/>
	public string PathHierarchy => BuiltInAnalysis.Tokenizers.PathHierarchy;
}

/// <summary>Base class providing access to built-in Elasticsearch token filters.</summary>
public class TokenFiltersAccessor
{
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Lowercase"/>
	public string Lowercase => BuiltInAnalysis.TokenFilters.Lowercase;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Uppercase"/>
	public string Uppercase => BuiltInAnalysis.TokenFilters.Uppercase;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.AsciiFolding"/>
	public string AsciiFolding => BuiltInAnalysis.TokenFilters.AsciiFolding;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Length"/>
	public string Length => BuiltInAnalysis.TokenFilters.Length;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Truncate"/>
	public string Truncate => BuiltInAnalysis.TokenFilters.Truncate;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Trim"/>
	public string Trim => BuiltInAnalysis.TokenFilters.Trim;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Unique"/>
	public string Unique => BuiltInAnalysis.TokenFilters.Unique;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Reverse"/>
	public string Reverse => BuiltInAnalysis.TokenFilters.Reverse;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Elision"/>
	public string Elision => BuiltInAnalysis.TokenFilters.Elision;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Stop"/>
	public string Stop => BuiltInAnalysis.TokenFilters.Stop;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.KeywordMarker"/>
	public string KeywordMarker => BuiltInAnalysis.TokenFilters.KeywordMarker;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Snowball"/>
	public string Snowball => BuiltInAnalysis.TokenFilters.Snowball;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Stemmer"/>
	public string Stemmer => BuiltInAnalysis.TokenFilters.Stemmer;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.StemmerOverride"/>
	public string StemmerOverride => BuiltInAnalysis.TokenFilters.StemmerOverride;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.PorterStem"/>
	public string PorterStem => BuiltInAnalysis.TokenFilters.PorterStem;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.KStem"/>
	public string KStem => BuiltInAnalysis.TokenFilters.KStem;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Synonym"/>
	public string Synonym => BuiltInAnalysis.TokenFilters.Synonym;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.SynonymGraph"/>
	public string SynonymGraph => BuiltInAnalysis.TokenFilters.SynonymGraph;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.NGram"/>
	public string NGram => BuiltInAnalysis.TokenFilters.NGram;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.EdgeNGram"/>
	public string EdgeNGram => BuiltInAnalysis.TokenFilters.EdgeNGram;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Shingle"/>
	public string Shingle => BuiltInAnalysis.TokenFilters.Shingle;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.WordDelimiter"/>
	public string WordDelimiter => BuiltInAnalysis.TokenFilters.WordDelimiter;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.WordDelimiterGraph"/>
	public string WordDelimiterGraph => BuiltInAnalysis.TokenFilters.WordDelimiterGraph;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.FlattenGraph"/>
	public string FlattenGraph => BuiltInAnalysis.TokenFilters.FlattenGraph;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Multiplexer"/>
	public string Multiplexer => BuiltInAnalysis.TokenFilters.Multiplexer;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Condition"/>
	public string Condition => BuiltInAnalysis.TokenFilters.Condition;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.PredicateTokenFilter"/>
	public string PredicateTokenFilter => BuiltInAnalysis.TokenFilters.PredicateTokenFilter;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.RemoveDuplicates"/>
	public string RemoveDuplicates => BuiltInAnalysis.TokenFilters.RemoveDuplicates;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Classic"/>
	public string Classic => BuiltInAnalysis.TokenFilters.Classic;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Apostrophe"/>
	public string Apostrophe => BuiltInAnalysis.TokenFilters.Apostrophe;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.DecimalDigit"/>
	public string DecimalDigit => BuiltInAnalysis.TokenFilters.DecimalDigit;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Fingerprint"/>
	public string Fingerprint => BuiltInAnalysis.TokenFilters.Fingerprint;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.MinHash"/>
	public string MinHash => BuiltInAnalysis.TokenFilters.MinHash;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.CommonGrams"/>
	public string CommonGrams => BuiltInAnalysis.TokenFilters.CommonGrams;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.CjkBigram"/>
	public string CjkBigram => BuiltInAnalysis.TokenFilters.CjkBigram;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.CjkWidth"/>
	public string CjkWidth => BuiltInAnalysis.TokenFilters.CjkWidth;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.DelimitedPayload"/>
	public string DelimitedPayload => BuiltInAnalysis.TokenFilters.DelimitedPayload;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.KeepWords"/>
	public string KeepWords => BuiltInAnalysis.TokenFilters.KeepWords;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.KeepTypes"/>
	public string KeepTypes => BuiltInAnalysis.TokenFilters.KeepTypes;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.PatternCapture"/>
	public string PatternCapture => BuiltInAnalysis.TokenFilters.PatternCapture;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.PatternReplace"/>
	public string PatternReplace => BuiltInAnalysis.TokenFilters.PatternReplace;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Phonetic"/>
	public string Phonetic => BuiltInAnalysis.TokenFilters.Phonetic;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.IcuFolding"/>
	public string IcuFolding => BuiltInAnalysis.TokenFilters.IcuFolding;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.IcuNormalizer"/>
	public string IcuNormalizer => BuiltInAnalysis.TokenFilters.IcuNormalizer;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.IcuTransform"/>
	public string IcuTransform => BuiltInAnalysis.TokenFilters.IcuTransform;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.IcuCollation"/>
	public string IcuCollation => BuiltInAnalysis.TokenFilters.IcuCollation;
	/// <inheritdoc cref="BuiltInAnalysis.TokenFilters.Hunspell"/>
	public string Hunspell => BuiltInAnalysis.TokenFilters.Hunspell;
}

/// <summary>Base class providing access to built-in Elasticsearch character filters.</summary>
public class CharFiltersAccessor
{
	/// <inheritdoc cref="BuiltInAnalysis.CharFilters.HtmlStrip"/>
	public string HtmlStrip => BuiltInAnalysis.CharFilters.HtmlStrip;
	/// <inheritdoc cref="BuiltInAnalysis.CharFilters.Mapping"/>
	public string Mapping => BuiltInAnalysis.CharFilters.Mapping;
	/// <inheritdoc cref="BuiltInAnalysis.CharFilters.PatternReplace"/>
	public string PatternReplace => BuiltInAnalysis.CharFilters.PatternReplace;
	/// <inheritdoc cref="BuiltInAnalysis.CharFilters.IcuNormalizer"/>
	public string IcuNormalizer => BuiltInAnalysis.CharFilters.IcuNormalizer;
}

/// <summary>Base class providing access to normalizers (empty base, custom normalizers added by generator).</summary>
public class NormalizersAccessor
{
}
