// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json;
using Elastic.Mapping.Analysis;

namespace Elastic.Mapping.Tests;

public class SettingsJsonShapeTests
{
	[Test]
	public void IndexJson_PutsAnalysisDirectlyUnderSettings()
	{
		var json = TestMappingContext.LogEntry.Context.GetIndexJson();
		using var doc = JsonDocument.Parse(json);
		var settings = doc.RootElement.GetProperty("settings");

		settings.TryGetProperty("settings", out _).Should().BeFalse("settings must not be wrapped twice");
		settings.TryGetProperty("analysis", out var analysis).Should().BeTrue();
		analysis.GetProperty("analyzer").TryGetProperty("log_message_analyzer", out _).Should().BeTrue();
	}

	[Test]
	public void BuildFullSettingsJson_MergesAtTheRoot_WithExactShape()
	{
		var json = ElasticsearchTypeContext.BuildFullSettingsJson(
			"""{"number_of_shards":1}""",
			a => a.Analyzer("my_analyzer", x => x.Custom().Tokenizer("standard")),
			new Dictionary<string, string> { ["refresh_interval"] = "5s" });

		json.Should().Be("""{"number_of_shards":1,"analysis":{"analyzer":{"my_analyzer":{"type":"custom","tokenizer":"standard"}}},"refresh_interval":"5s"}""");
	}

	[Test]
	public void BuildFullSettingsJson_OrdersIndexSettingsOrdinally()
	{
		var json = ElasticsearchTypeContext.BuildFullSettingsJson(
			"{}", null, new Dictionary<string, string> { ["z"] = "1", ["a_x"] = "2", ["aB"] = "3" });

		json.Should().Be("""{"aB":"3","a_x":"2","z":"1"}""");
	}

	[Test]
	public void MergeIntoSettings_MergesAtTheRoot()
	{
		var analysis = new AnalysisBuilder().Analyzer("my_analyzer", x => x.Custom().Tokenizer("standard")).Build();
		using var doc = JsonDocument.Parse(analysis.MergeIntoSettings("""{"number_of_shards":1}"""));
		doc.RootElement.TryGetProperty("settings", out _).Should().BeFalse();
		doc.RootElement.GetProperty("analysis").GetProperty("analyzer").TryGetProperty("my_analyzer", out _).Should().BeTrue();
	}
}

public class HashStabilityTests
{
	[Test]
	public void ComputeHash_IgnoresWhitespace_AfterAStringEndingInAnEscapedBackslash()
	{
		var compact = ElasticsearchTypeContext.ComputeHash("""{"a":"x\\","b":1}""");
		var spaced = ElasticsearchTypeContext.ComputeHash("{ \"a\": \"x\\\\\",\n  \"b\": 1 }");
		spaced.Should().Be(compact);
	}

	[Test]
	public void ComputeHash_KeepsWhitespace_InsideStringsWithEscapedQuotes()
	{
		ElasticsearchTypeContext.ComputeHash("""{"a":"x \" y"}""").Should().NotBe(ElasticsearchTypeContext.ComputeHash("""{"a":"x \"y"}"""));
	}

	[Test]
	public void AnalysisToJson_OrdersNamesOrdinally_WhateverTheDeclarationOrder()
	{
		var forward = new AnalysisBuilder()
			.Analyzer("a_one", x => x.Custom().Tokenizer("standard"))
			.Analyzer("B_two", x => x.Custom().Tokenizer("standard"))
			.Analyzer("c_three", x => x.Custom().Tokenizer("standard"))
			.Build().ToJsonString();
		var reverse = new AnalysisBuilder()
			.Analyzer("c_three", x => x.Custom().Tokenizer("standard"))
			.Analyzer("B_two", x => x.Custom().Tokenizer("standard"))
			.Analyzer("a_one", x => x.Custom().Tokenizer("standard"))
			.Build().ToJsonString();

		reverse.Should().Be(forward);
		forward.IndexOf("B_two", StringComparison.Ordinal).Should().BeLessThan(forward.IndexOf("a_one", StringComparison.Ordinal));
	}
}
