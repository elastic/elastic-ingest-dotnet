// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Mapping.Analysis;
using Elastic.Mapping.Mappings;

namespace Elastic.Mapping.Tests;

public class OverrideMergeTests
{
	private const string Base = """
		{"properties":{
		  "title":{"type":"text","analyzer":"english","norms":false,"fields":{"raw":{"type":"keyword"}}},
		  "obj":{"type":"object","properties":{"a":{"type":"keyword"}}}
		}}
		""";

	private static JsonNode Merge(MappingsBuilder<object> builder, string json = Base) =>
		JsonNode.Parse(builder.Build().MergeIntoMappings(json))!;

	[Test]
	public void Override_ReplacesTheDefinition_AndDropsKeysTheNewTypeDoesNotHave()
	{
		var merged = Merge(new MappingsBuilder<object>().AddPropertyField("title", f => f.Keyword()));
		var title = merged["properties"]!["title"]!.AsObject();

		title["type"]!.GetValue<string>().Should().Be("keyword");
		title.ContainsKey("analyzer").Should().BeFalse("a keyword field has no analyzer");
		title.ContainsKey("norms").Should().BeFalse();
	}

	[Test]
	public void Override_OfTheSameType_AddsToTheBase_AndKeepsItsAnalyzer()
	{
		// the shape of HashableArticle: the attribute gives the analyzer, the configuration only adds a multi-field
		var merged = Merge(new MappingsBuilder<object>().AddPropertyField("title", f => f.Text().MultiField("keyword", mf => mf.Keyword().IgnoreAbove(256))));
		var title = merged["properties"]!["title"]!.AsObject();

		title["analyzer"]!.GetValue<string>().Should().Be("english");
		title["norms"]!.GetValue<bool>().Should().BeFalse();
		title["fields"]!["raw"]!["type"]!.GetValue<string>().Should().Be("keyword", "the base multi-field stays");
		title["fields"]!["keyword"]!["ignore_above"]!.GetValue<int>().Should().Be(256);
	}

	[Test]
	public void Override_OfTheSameType_ReplacesTheKeysItSets()
	{
		var merged = Merge(new MappingsBuilder<object>().AddPropertyField("title", f => f.Text().Analyzer("german")));
		merged["properties"]!["title"]!["analyzer"]!.GetValue<string>().Should().Be("german");
	}

	[Test]
	public void Override_ToALeafType_DropsTheSubProperties()
	{
		var merged = Merge(new MappingsBuilder<object>().AddPropertyField("obj", f => f.Keyword()));
		merged["properties"]!["obj"]!.AsObject().ContainsKey("properties").Should().BeFalse();
	}

	[Test]
	public void Override_OfAnObject_KeepsTheBaseSubProperties()
	{
		var merged = Merge(new MappingsBuilder<object>().AddPropertyField("obj", f => f.Object()));
		merged["properties"]!["obj"]!["properties"]!["a"]!["type"]!.GetValue<string>().Should().Be("keyword");
	}

	[Test]
	public void AnalysisBuilder_DuplicateName_ThrowsAnExceptionThatNamesTheComponent()
	{
		var builder = new AnalysisBuilder()
			.Analyzer("dup_analyzer", a => a.Custom().Tokenizer("standard"))
			.Analyzer("dup_analyzer", a => a.Custom().Tokenizer("whitespace"));

		ArgumentException? ex = null;
		try { _ = builder.Build(); }
		catch (ArgumentException e) { ex = e; }

		ex.Should().NotBeNull();
		ex!.Message.Should().Contain("analyzer 'dup_analyzer' is defined more than once");
	}

	private static MappingOverrides WithSource(string source)
	{
		var builder = new MappingsBuilder<object>();
		typeof(MappingsBuilderBase<MappingsBuilder<object>>)
			.GetMethod("AddMergeSource", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
			.Invoke(builder, [source]);
		return builder.Build();
	}

	[Test]
	public void MergeSource_AddsDynamicTemplates_ThatTheTargetDoesNotHaveByName()
	{
		const string target = """{"dynamic_templates":[{"strings":{"match_mapping_type":"string","mapping":{"type":"keyword"}}}],"properties":{}}""";
		const string source = """{"dynamic_templates":[{"strings":{"match_mapping_type":"string","mapping":{"type":"text"}}},{"longs":{"match_mapping_type":"long","mapping":{"type":"long"}}}],"properties":{"x":{"type":"keyword"}}}""";

		var merged = JsonNode.Parse(WithSource(source).MergeIntoMappings(target))!;
		var templates = merged["dynamic_templates"]!.AsArray();

		templates.Select(t => t!.AsObject().First().Key).Should().Equal("strings", "longs");
		templates[0]!["strings"]!["mapping"]!["type"]!.GetValue<string>().Should().Be("keyword", "the target wins");
	}

	[Test]
	public void MergeSource_DoesNotCopyDocumentLevelSettings()
	{
		const string target = """{"properties":{}}""";
		const string source = """{"dynamic":"strict","_source":{"enabled":false},"_meta":{"owner":"other"},"properties":{"x":{"type":"keyword"}}}""";

		var merged = JsonNode.Parse(WithSource(source).MergeIntoMappings(target))!.AsObject();
		merged.ContainsKey("dynamic").Should().BeFalse();
		merged.ContainsKey("_source").Should().BeFalse();
		merged.ContainsKey("_meta").Should().BeFalse();
		merged["properties"]!["x"].Should().NotBeNull();
	}

	[Test]
	public void MergeSource_ObjectOverALeafOfTheTarget_DoesNotGiveTheLeafProperties()
	{
		const string target = """{"properties":{"e":{"type":"keyword"},"o":{"type":"object","properties":{"a":{"type":"keyword"}}}}}""";
		const string source = """{"properties":{"e":{"type":"object","properties":{"x":{"type":"keyword"}}},"o":{"type":"text","fields":{"raw":{"type":"keyword"}}}}}""";

		var merged = JsonNode.Parse(WithSource(source).MergeIntoMappings(target))!["properties"]!;

		merged["e"]!.AsObject().ContainsKey("properties").Should().BeFalse("a keyword cannot have sub-properties");
		merged["o"]!.AsObject().ContainsKey("fields").Should().BeFalse("an object cannot have multi-fields");
		merged["o"]!["properties"]!["a"].Should().NotBeNull();
	}
}
