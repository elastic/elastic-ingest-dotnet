// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json;
using System.Text.Json.Nodes;
using CsCheck;
using Elastic.Mapping.Analysis;
using Elastic.Mapping.Analysis.Builders;
using Elastic.Mapping.Mappings;
using Elastic.Mapping.Mappings.Builders;

namespace Elastic.Mapping.Tests;

/// <summary>
/// Properties of the runtime half of Elastic.Mapping: the JSON every builder writes is well formed, the merge of overrides
/// and sources behaves like a merge, and the hash depends on the content of the JSON and nothing else.
/// </summary>
public class MappingProperties
{
	private const string Letters = "abcdefghijklmnopqrstuvwxyz_";

	private static readonly Gen<string> Name = Gen.String[Gen.Char[Letters], 1, 12];

	// ── every builder writes well formed JSON with a type ───────────────

	private static readonly (string Kind, Func<FieldBuilder, string, FieldBuilder> Build)[] FieldKinds =
	[
		("text", (f, s) => f.Text().Analyzer(s)),
		("keyword", (f, _) => f.Keyword()),
		("date", (f, _) => f.Date()),
		("long", (f, _) => f.Long()),
		("integer", (f, _) => f.Integer()),
		("short", (f, _) => f.Short()),
		("byte", (f, _) => f.Byte()),
		("double", (f, _) => f.Double()),
		("float", (f, _) => f.Float()),
		("boolean", (f, _) => f.Boolean()),
		("ip", (f, _) => f.Ip()),
		("geo_point", (f, _) => f.GeoPoint()),
		("geo_shape", (f, _) => f.GeoShape()),
		("nested", (f, _) => f.Nested()),
		("object", (f, _) => f.Object()),
		("completion", (f, s) => f.Completion().Analyzer(s)),
		("dense_vector", (f, _) => f.DenseVector().Dims(8)),
		("semantic_text", (f, s) => f.SemanticText().InferenceId(s)),
		("search_as_you_type", (f, _) => f.SearchAsYouType()),
		("flattened", (f, _) => f.Flattened()),
		("binary", (f, _) => f.Binary()),
		("integer_range", (f, _) => f.Range("integer_range")),
		("alias", (f, s) => f.Alias(s)),
		("percolator", (f, _) => f.Percolator()),
		("rank_feature", (f, _) => f.RankFeature()),
		("rank_features", (f, _) => f.RankFeatures()),
		("histogram", (f, _) => f.Histogram()),
		("constant_keyword", (f, s) => f.ConstantKeyword().Value(s)),
		("wildcard", (f, _) => f.Wildcard()),
		("token_count", (f, s) => f.TokenCount().Analyzer(s)),
		("version", (f, _) => f.Version()),
		("custom", (f, s) => f.Raw(s))
	];

	private static void WellFormedWithType(System.Text.Json.Nodes.JsonObject json, string what)
	{
		using var doc = JsonDocument.Parse(json.ToJsonString());
		doc.RootElement.TryGetProperty("type", out var type).Should().BeTrue($"{what} must write a type");
		type.GetString().Should().NotBeNullOrWhiteSpace(what);
	}

	[Test]
	public void EveryFieldBuilder_WritesJsonThatParsesAndHasAType()
	{
		Gen.Select(Gen.Int[0, FieldKinds.Length - 1], Name).Sample(x =>
		{
			var (kind, build) = FieldKinds[x.Item1];
			var overrides = new MappingsBuilder<object>().AddPropertyField("f", f => build(f, x.Item2)).Build();
			WellFormedWithType(overrides.Fields["f"].ToJson(), kind);
		}, iter: 600);
	}

	private static readonly Func<TokenFilterBuilder, string, TokenFilterBuilder>[] FilterKinds =
	[
		(t, _) => t.EdgeNGram(),
		(t, w) => t.Stop().StopwordsList(w),
		(t, w) => t.Stemmer().Language(w),
		(t, w) => t.StemmerOverride().Rules($"{w} => {w}"),
		(t, _) => t.Shingle(),
		(t, _) => t.WordDelimiterGraph(),
		(t, w) => t.PatternCapture().Pattern(w),
		(t, w) => t.PatternReplace().Pattern(w),
		(t, w) => t.Synonym().Synonyms($"{w}, {w}x"),
		(t, w) => t.SynonymGraph().SynonymsSet(w),
		(t, _) => t.Lowercase(),
		(t, _) => t.Uppercase(),
		(t, _) => t.AsciiFolding(),
		(t, _) => t.Trim(),
		(t, _) => t.Truncate(),
		(t, _) => t.Unique(),
		(t, _) => t.Length(),
		(t, _) => t.NGram(),
		(t, _) => t.Reverse(),
		(t, w) => t.Elision().Articles(w),
		(t, w) => t.Snowball(w),
		(t, _) => t.KStem(),
		(t, _) => t.PorterStem(),
		(t, w) => t.KeepWords().KeepWords(w),
		(t, w) => t.KeepTypes().Types(w),
		(t, w) => t.Multiplexer().Filters(w),
		(t, w) => t.Condition().Filter(w).Script("true"),
		(t, w) => t.PredicateTokenFilter(w),
		(t, w) => t.Hunspell().Locale(w),
		(t, w) => t.CommonGrams().CommonWords(w)
	];

	[Test]
	public void EveryTokenFilterBuilder_WritesJsonThatParsesAndHasAType()
	{
		Gen.Select(Gen.Int[0, FilterKinds.Length - 1], Name).Sample(x =>
		{
			var settings = new AnalysisBuilder().TokenFilter("f", t => FilterKinds[x.Item1](t, x.Item2)).Build();
			WellFormedWithType(settings.TokenFilters["f"].ToJson(), $"filter kind #{x.Item1}");
		}, iter: 600);
	}

	[Test]
	public void EveryTokenizerCharFilterAndAnalyzerBuilder_WritesJsonThatParsesAndHasAType()
	{
		Name.Sample(w =>
		{
			var settings = new AnalysisBuilder()
				.Tokenizer("t1", t => t.Pattern().PatternValue(w))
				.Tokenizer("t2", t => t.CharGroup().TokenizeOnChars(w))
				.Tokenizer("t3", t => t.EdgeNGram())
				.Tokenizer("t4", t => t.NGram())
				.Tokenizer("t5", t => t.PathHierarchy())
				.Tokenizer("t6", t => t.UaxUrlEmail())
				.Tokenizer("t7", t => t.Keyword())
				.Tokenizer("t8", t => t.Standard())
				.Tokenizer("t9", t => t.Whitespace())
				.Tokenizer("t10", t => t.SimplePattern(w))
				.Tokenizer("t11", t => t.SimplePatternSplit(w))
				.CharFilter("c1", c => c.PatternReplace().Pattern(w))
				.CharFilter("c2", c => c.Mapping().Mappings($"{w} => x"))
				.CharFilter("c3", c => c.HtmlStrip())
				.CharFilter("c4", c => c.KuromojiIterationMark())
				.CharFilter("c5", c => c.IcuNormalizer())
				.Analyzer("a1", a => a.Custom().Tokenizer(w))
				.Analyzer("a2", a => a.Pattern().PatternValue(w))
				.Analyzer("a3", a => a.Standard())
				.Analyzer("a4", a => a.Simple())
				.Analyzer("a5", a => a.Whitespace())
				.Analyzer("a6", a => a.Keyword())
				.Analyzer("a7", a => a.Language(w))
				.Analyzer("a8", a => a.Fingerprint())
				.Build();

			foreach (var (name, def) in settings.Tokenizers)
				WellFormedWithType(def.ToJson(), name);
			foreach (var (name, def) in settings.CharFilters)
				WellFormedWithType(def.ToJson(), name);
			foreach (var (name, def) in settings.Analyzers)
				WellFormedWithType(def.ToJson(), name);
		}, iter: 200);
	}

	// ── required parameters ──────────────────────────────────────────────

	[Test]
	public void WordListFilters_BuildExactlyWhenOneOfTheirRequiredParametersIsGiven()
	{
		// each filter takes an inline list, a path, or (synonyms) a set; any non-empty subset must build and be written, the empty one must not
		Gen.Select(Gen.Bool, Gen.Bool, Gen.Bool, Name).Sample(x =>
		{
			var (inline, path, set, word) = x;

			void Check(string type, string inlineKey, string pathKey, string? setKey, Func<TokenFilterBuilder, bool, bool, bool, string, TokenFilterBuilder> build)
			{
				var useSet = set && setKey != null;
				var any = inline || path || useSet;
				AnalysisSettings? settings = null;
				Exception? error = null;
				try { settings = new AnalysisBuilder().TokenFilter("f", t => build(t, inline, path, useSet, word)).Build(); }
				catch (ArgumentException e) { error = e; }

				if (!any)
				{
					error.Should().NotBeNull($"{type} without {inlineKey}/{pathKey} cannot work");
					return;
				}

				error.Should().BeNull(error?.Message);
				var json = settings!.TokenFilters["f"].ToJson();
				(json.ContainsKey(inlineKey) == inline).Should().BeTrue(type + " " + inlineKey);
				(json.ContainsKey(pathKey) == path).Should().BeTrue(type + " " + pathKey);
				if (setKey != null)
					(json.ContainsKey(setKey) == useSet).Should().BeTrue(type + " " + setKey);
			}

			Check("keep", "keep_words", "keep_words_path", null, (t, i, p, _, w) =>
			{
				var b = t.KeepWords();
				if (i) b = b.KeepWords(w);
				if (p) b = b.KeepWordsPath(w);
				return b;
			});
			Check("common_grams", "common_words", "common_words_path", null, (t, i, p, _, w) =>
			{
				var b = t.CommonGrams();
				if (i) b = b.CommonWords(w);
				if (p) b = b.CommonWordsPath(w);
				return b;
			});
			Check("elision", "articles", "articles_path", null, (t, i, p, _, w) =>
			{
				var b = t.Elision();
				if (i) b = b.Articles(w);
				if (p) b = b.ArticlesPath(w);
				return b;
			});
			Check("stemmer_override", "rules", "rules_path", null, (t, i, p, _, w) =>
			{
				var b = t.StemmerOverride();
				if (i) b = b.Rules($"{w} => {w}");
				if (p) b = b.RulesPath(w);
				return b;
			});
			Check("synonym", "synonyms", "synonyms_path", "synonyms_set", (t, i, p, s, w) =>
			{
				var b = t.Synonym();
				if (i) b = b.Synonyms($"{w}, {w}x");
				if (p) b = b.SynonymsPath(w);
				if (s) b = b.SynonymsSet(w);
				return b;
			});
			Check("synonym_graph", "synonyms", "synonyms_path", "synonyms_set", (t, i, p, s, w) =>
			{
				var b = t.SynonymGraph();
				if (i) b = b.Synonyms($"{w}, {w}x");
				if (p) b = b.SynonymsPath(w);
				if (s) b = b.SynonymsSet(w);
				return b;
			});
		}, iter: 100);
	}

	// ── names are unique ─────────────────────────────────────────────────

	[Test]
	public void AnalysisBuild_ThrowsExactlyWhenAComponentNameIsUsedTwice()
	{
		Name.Array[0, 8].Sample(names =>
		{
			var builder = new AnalysisBuilder();
			foreach (var n in names)
				builder.Analyzer(n, a => a.Custom().Tokenizer("standard"));

			var duplicate = names.Distinct().Count() != names.Length;
			ArgumentException? error = null;
			try { _ = builder.Build(); }
			catch (ArgumentException e) { error = e; }

			(error != null).Should().Be(duplicate);
			if (error != null)
				names.Any(n => error.Message.Contains($"'{n}'")).Should().BeTrue(error.Message);
		}, iter: 400);
	}

	// ── the settings JSON ────────────────────────────────────────────────

	[Test]
	public void BuildFullSettingsJson_HasNoNestedSettings_AndContainsEveryConfiguredComponent()
	{
		Gen.Select(Name.Array[1, 5], Name.Array[0, 4], Gen.Bool).Sample(x =>
		{
			var (analyzers, filters, withBase) = (x.Item1.Distinct().ToArray(), x.Item2.Distinct().ToArray(), x.Item3);
			var json = ElasticsearchTypeContext.BuildFullSettingsJson(
				withBase ? """{"number_of_shards":1,"analysis":{"analyzer":{"existing":{"type":"standard"}}}}""" : "{}",
				a =>
				{
					foreach (var n in analyzers)
						a = a.Analyzer("a_" + n, x => x.Custom().Tokenizer("standard"));
					foreach (var n in filters)
						a = a.TokenFilter("f_" + n, t => t.Lowercase());
					return a;
				},
				null);

			var root = JsonNode.Parse(json)!.AsObject();
			root.ContainsKey("settings").Should().BeFalse();
			var analysis = root["analysis"]!.AsObject();
			foreach (var n in analyzers)
				analysis["analyzer"]!.AsObject().ContainsKey("a_" + n).Should().BeTrue("a_" + n);
			foreach (var n in filters)
				analysis["filter"]!.AsObject().ContainsKey("f_" + n).Should().BeTrue("f_" + n);
			if (withBase)
				analysis["analyzer"]!.AsObject().ContainsKey("existing").Should().BeTrue("components of the base survive");
		}, iter: 300);
	}

	// ── merging mappings ─────────────────────────────────────────────────

	private static readonly string[] Types = ["keyword", "text", "long", "date", "boolean", "ip"];

	/// <summary>A mapping with leaf fields and objects up to two levels deep, as a field-name to type map of dotted paths.</summary>
	private static readonly Gen<Dictionary<string, string>> Paths =
		Gen.Select(Name, Name, Gen.Int[0, Types.Length - 1], Gen.Bool).Array[1, 8].Select(items =>
		{
			var paths = new Dictionary<string, string>();
			foreach (var (a, b, type, nested) in items)
			{
				if (paths.ContainsKey(a))
					continue; // a leaf and an object cannot share a name
				if (nested)
					paths[a + "." + b] = Types[type];
				else
					paths[a] = Types[type];
			}
			return RemoveClashes(paths);
		});

	/// <summary>Drops the leaf paths that are also the parent of a nested path, which cannot be both.</summary>
	private static Dictionary<string, string> RemoveClashes(Dictionary<string, string> paths)
	{
		var parents = paths.Keys.Where(k => k.Contains('.')).Select(k => k.Substring(0, k.IndexOf('.'))).ToHashSet();
		return paths.Where(kv => !parents.Contains(kv.Key) || kv.Key.Contains('.')).ToDictionary(kv => kv.Key, kv => kv.Value);
	}

	private static string ToMappingJson(Dictionary<string, string> paths)
	{
		var properties = new JsonObject();
		foreach (var (path, type) in paths.OrderBy(p => p.Key, StringComparer.Ordinal))
		{
			var parts = path.Split('.');
			var current = properties;
			for (var i = 0; i < parts.Length - 1; i++)
			{
				if (current[parts[i]] is not JsonObject parent)
				{
					parent = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
					current[parts[i]] = parent;
				}
				current = parent["properties"]!.AsObject();
			}
			current[parts[^1]] = new JsonObject { ["type"] = type };
		}
		return new JsonObject { ["properties"] = properties }.ToJsonString();
	}

	private static void CollectLeafTypes(JsonObject properties, string prefix, Dictionary<string, string> into)
	{
		foreach (var (name, node) in properties)
		{
			if (node is not JsonObject def)
				continue;
			var path = prefix + name;
			if (def["properties"] is JsonObject children)
				CollectLeafTypes(children, path + ".", into);
			else
				into[path] = def["type"]!.GetValue<string>();
		}
	}

	private static MappingOverrides WithMergeSource(string source, Dictionary<string, string>? overridePaths = null)
	{
		var builder = new MappingsBuilder<object>();
		foreach (var (path, type) in overridePaths ?? [])
			builder.AddPropertyField(path, f => type switch { "text" => f.Text(), "long" => f.Long(), "date" => f.Date(), "boolean" => f.Boolean(), "ip" => f.Ip(), _ => f.Keyword() });
		typeof(MappingsBuilderBase<MappingsBuilder<object>>)
			.GetMethod("AddMergeSource", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
			.Invoke(builder, [source]);
		return builder.Build();
	}

	private static string WithTemplates(string mappingJson, string[] names)
	{
		var node = JsonNode.Parse(mappingJson)!.AsObject();
		node["dynamic_templates"] = new JsonArray(names.Distinct().Select(n =>
			(JsonNode?)new JsonObject { [n] = new JsonObject { ["match"] = "*_" + n, ["mapping"] = new JsonObject { ["type"] = "keyword" } } }).ToArray());
		return node.ToJsonString();
	}

	[Test]
	public void MergeIntoMappings_IsIdempotent()
	{
		Gen.Select(Paths, Paths, Paths, Name.Array[0, 3], Name.Array[0, 3]).Sample(x =>
		{
			var (basePaths, sourcePaths, overridePaths, baseTemplates, sourceTemplates) = x;
			var overrides = WithMergeSource(WithTemplates(ToMappingJson(sourcePaths), sourceTemplates), overridePaths);
			var once = overrides.MergeIntoMappings(WithTemplates(ToMappingJson(basePaths), baseTemplates));
			var twice = overrides.MergeIntoMappings(once);

			twice.Should().Be(once);
		}, iter: 300);
	}

	[Test]
	public void MergeSource_NeverChangesWhatTheMappingAlreadyHas()
	{
		Gen.Select(Paths, Paths).Sample(x =>
		{
			var (basePaths, sourcePaths) = x;
			var merged = JsonNode.Parse(WithMergeSource(ToMappingJson(sourcePaths)).MergeIntoMappings(ToMappingJson(basePaths)))!;

			var leaves = new Dictionary<string, string>();
			CollectLeafTypes(merged["properties"]!.AsObject(), "", leaves);

			foreach (var (path, type) in basePaths)
				leaves.Should().ContainKey(path).WhoseValue.Should().Be(type, "the base wins at " + path);
			foreach (var (path, type) in sourcePaths.Where(s => !basePaths.ContainsKey(s.Key) && !basePaths.Keys.Any(b => s.Key.StartsWith(b + ".", StringComparison.Ordinal) || b.StartsWith(s.Key + ".", StringComparison.Ordinal))))
				leaves.Should().ContainKey(path, "a path only the source has is added").WhoseValue.Should().Be(type);
		}, iter: 300);
	}

	// ── the hash ─────────────────────────────────────────────────────────

	/// <summary>
/// A JSON object whose string values contain quotes, backslashes and spaces, the characters Minify has to track. The tests write it with the
/// relaxed encoder, which keeps an escaped quote as <c>\"</c>; the default encoder writes <c>\u0022</c>, which would not exercise the escape state.
/// </summary>
	private static readonly Gen<JsonObject> Documents =
		Gen.String[Gen.Char["ab \\\"\n\t/ {}[]:,"], 0, 10].Array[1, 6].Select(values =>
		{
			var obj = new JsonObject();
			for (var i = 0; i < values.Length; i++)
				obj["k" + i] = values[i];
			obj["n"] = new JsonObject { ["x"] = 1, ["y"] = new JsonArray(values.Select(v => (JsonNode?)v).ToArray()) };
			return obj;
		});

	[Test]
	public void ComputeHash_IsTheSame_WhateverTheWhitespaceBetweenTokens()
	{
		Documents.Sample(doc =>
		{
			var compact = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
			var hash = ElasticsearchTypeContext.ComputeHash(compact);

			// the same document with whitespace between the tokens only: indented with spaces of two widths, and with tabs
			foreach (var (indentChar, indentSize) in new[] { (' ', 1), (' ', 4), ('\t', 1) })
			{
				using var stream = new MemoryStream();
				using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentCharacter = indentChar, IndentSize = indentSize, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
					doc.WriteTo(writer);
				var variant = System.Text.Encoding.UTF8.GetString(stream.ToArray());

				JsonNode.Parse(variant)!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Should().Be(compact, "a variant must only differ in whitespace");
				ElasticsearchTypeContext.ComputeHash(variant).Should().Be(hash);
			}
		}, iter: 500);
	}

	[Test]
	public void ComputeHash_DiffersWhenAStringValueDiffers()
	{
		Gen.Select(Documents, Name).Sample(x =>
		{
			var (doc, extra) = x;
			var changed = (JsonObject)doc.DeepClone();
			changed["k0"] = (doc["k0"]?.GetValue<string>() ?? "") + extra;
			ElasticsearchTypeContext.ComputeHash(changed.ToJsonString()).Should().NotBe(ElasticsearchTypeContext.ComputeHash(doc.ToJsonString()));
		}, iter: 300);
	}

	[Test]
	public void ComputeHash_IsAFunctionOfTheContentOnly_SoItIsTheSameInEveryProcess()
	{
		// a hash built on string.GetHashCode or on anything per process would differ from this constant in some runs
		ElasticsearchTypeContext.ComputeHash("""{"settings":{"number_of_shards":1},"mappings":{"properties":{"a":{"type":"keyword"}}}}""")
			.Should().Be("569a046b848a518e");
	}
}
