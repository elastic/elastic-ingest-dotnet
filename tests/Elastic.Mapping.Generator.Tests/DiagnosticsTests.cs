// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>
/// A context the generator can write compiles; one it cannot is reported at its source, never left to
/// fail with compile errors in generated files nobody wrote.
/// </summary>
public class DiagnosticsTests
{
	private const string Doc = "public class Doc { [Id] [Keyword] public string Id { get; set; } = \"\"; [Text] public string Title { get; set; } = \"\"; }\n";
	private const string Context = "[ElasticsearchMappingContext]\n[Index<Doc>(Name = \"docs\")]\npublic static partial class Ctx { }\n";

	private static string Message(Diagnostic diagnostic) => diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);

	private static string Source(string body) => Sources.Usings + body;

	private static void ShouldGenerateAndCompile(string source, LanguageVersion? languageVersion = null)
	{
		var result = languageVersion is { } v ? GeneratorHarness.Run(v, source) : GeneratorHarness.Run(source);
		result.GeneratorDiagnostics.Should().BeEmpty(string.Join("\n", result.GeneratorDiagnostics.Select(Message)));
		result.HintNames.Should().NotBeEmpty();
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors.Take(8)));
	}

	private static Diagnostic ShouldReport(string source, string id, int line, LanguageVersion? languageVersion = null)
	{
		var result = languageVersion is { } v ? GeneratorHarness.Run(v, source) : GeneratorHarness.Run(source);
		var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == id, string.Join("\n", result.GeneratorDiagnostics.Select(Message))).Subject;
		diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
		diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(line, "the diagnostic points at the source: " + Message(diagnostic));
		result.HintNames.Should().BeEmpty("a context with a problem is not generated");
		result.CompilationErrors.Should().BeEmpty("the generator must not leave compile errors behind: " + string.Join("\n", result.CompilationErrors.Take(4)));
		return diagnostic;
	}

	// the line of the first line of the body: Usings is three lines of code plus the line this test adds
	private static int LineOf(string source, string text) => source.Split('\n').ToList().FindIndex(l => l.Contains(text));

	[Test]
	public void A_context_in_the_global_namespace_is_generated()
	{
		var source = Source(Doc + Context);
		ShouldGenerateAndCompile(source);
		GeneratorHarness.Run(source).Source("Ctx.g.cs").Should().NotContain("namespace");
	}

	[Test]
	public void A_nested_context_is_generated_inside_its_containing_types()
	{
		var source = Source("namespace Demo;\n" + Doc + "public static partial class Outer { public static partial class Inner {\n" + Context + "} }\n");
		ShouldGenerateAndCompile(source);

		var generated = GeneratorHarness.Run(source).Source("Outer.Inner.Ctx.g.cs");
		generated.Should().Contain("partial class Outer").And.Contain("partial class Inner").And.Contain("static partial class Ctx");
	}

	[Test]
	public void Two_nested_contexts_of_the_same_name_do_not_share_a_file()
	{
		var source = Source(
			"namespace Demo;\n" + Doc + "public static partial class A {\n" + Context + "}\npublic static partial class B {\n" + Context + "}\n"
		);
		ShouldGenerateAndCompile(source);
	}

	[Test]
	public void Containing_types_can_be_structs_and_records()
	{
		var source = Source("namespace Demo;\n" + Doc + "public partial record struct Holder { public static int X; }\npublic partial class Plain {\n" + Context + "}\n");
		ShouldGenerateAndCompile(source);
	}

	[Test]
	public void An_internal_document_type_gets_internal_extensions()
	{
		ShouldGenerateAndCompile(Source("namespace Demo;\n" + Doc.Replace("public class", "internal class") + Context));
		ShouldGenerateAndCompile(Source("namespace Demo;\n" + Doc.Replace("public class", "internal class") + Context.Replace("public static", "internal static")));
	}

	[Test]
	public void A_document_type_nested_in_an_internal_type_gets_internal_extensions()
	{
		ShouldGenerateAndCompile(
			Source("namespace Demo;\ninternal class Holder { " + Doc + " }\n[ElasticsearchMappingContext]\n[Index<Holder.Doc>(Name = \"docs\")]\ninternal static partial class Ctx;\n")
		);
	}

	[Test]
	[Arguments("int")]
	[Arguments("long")]
	[Arguments("System.Guid")]
	[Arguments("System.Guid?")]
	[Arguments("int?")]
	[Arguments("System.DateTimeOffset")]
	public void An_id_or_content_hash_of_any_type_is_written_as_text(string type)
	{
		var source = Source(
			"namespace Demo;\npublic class Doc { [Id] public " + type + " Id { get; set; } [ContentHash] public " + type + " Hash { get; set; } [Text] public string Title { get; set; } = \"\"; }\n" + Context
		);
		ShouldGenerateAndCompile(source);
	}

	[Test]
	[Arguments("System.DateTime")]
	[Arguments("System.DateTime?")]
	[Arguments("System.DateTimeOffset")]
	[Arguments("System.DateTimeOffset?")]
	public void Timestamp_batch_and_last_updated_properties_can_be_any_date_type(string type)
	{
		var source = Source(
			"namespace Demo;\npublic class Doc { [Id] [Keyword] public string Id { get; set; } = \"\"; [Timestamp] public " + type + " At { get; set; } [LastUpdated] public " + type
				+ " Updated { get; set; } [BatchIndexDate] public " + type + " Batch { get; set; } }\n" + Context
		);
		ShouldGenerateAndCompile(source);
	}

	[Test]
	public void Registrations_of_one_type_with_variants_are_generated()
	{
		var source = Source(
			"namespace Demo;\n" + Doc + "[ElasticsearchMappingContext]\n[Index<Doc>(Name = \"docs\", Variant = \"A\")]\n[Index<Doc>(Name = \"docs2\", Variant = \"B\")]\npublic static partial class Ctx;\n"
		);
		ShouldGenerateAndCompile(source);
	}

	[Test]
	public void A_context_that_is_not_partial_is_reported_at_the_context()
	{
		var source = Source("namespace Demo;\n" + Doc + Context.Replace("static partial", "static"));
		var diagnostic = ShouldReport(source, "EMAP003", LineOf(source, "public static class Ctx"));
		Message(diagnostic).Should().Contain("Ctx");
	}

	[Test]
	public void A_containing_type_that_is_not_partial_is_reported_at_that_type()
	{
		var source = Source("namespace Demo;\n" + Doc + "public static class Outer {\n" + Context + "}\n");
		var diagnostic = ShouldReport(source, "EMAP003", LineOf(source, "public static class Outer"));
		Message(diagnostic).Should().Contain("Outer");
	}

	[Test]
	public void A_record_context_is_reported()
	{
		var source = Source("namespace Demo;\n" + Doc + Context.Replace("static partial class Ctx", "partial record Ctx"));
		Message(ShouldReport(source, "EMAP004", LineOf(source, "partial record Ctx"))).Should().Contain("record");
	}

	[Test]
	public void A_document_type_registered_twice_is_reported_at_the_second_registration()
	{
		var source = Source("namespace Demo;\n" + Doc + "[ElasticsearchMappingContext]\n[Index<Doc>(Name = \"docs\")]\n[Index<Doc>(Name = \"docs2\")]\npublic static partial class Ctx;\n");
		ShouldReport(source, "EMAP006", LineOf(source, "\"docs2\""));
	}

	[Test]
	[Arguments("[Index<Doc>(Name = \"do\\\"cs\")]", "index name")]
	[Arguments("[Index<Doc>(Name = \"docs\", WriteAlias = \"a\\\\b\")]", "write alias")]
	[Arguments("[Index<Doc>(Name = \"docs\", Variant = \"not valid\")]", "Variant")]
	[Arguments("[DataStream<Doc>(Type = \"logs\", Dataset = \"a\\\"b\")]", "data stream dataset")]
	public void A_name_that_cannot_be_written_into_source_is_reported(string registration, string what)
	{
		var source = Source("namespace Demo;\n" + Doc + "[ElasticsearchMappingContext]\n" + registration + "\npublic static partial class Ctx;\n");
		Message(ShouldReport(source, "EMAP005", LineOf(source, registration))).Should().Contain(what);
	}

	[Test]
	public void A_field_name_with_a_quote_is_reported()
	{
		var source = Source(
			"namespace Demo;\npublic class Doc { [Id] [Keyword] public string Id { get; set; } = \"\"; [JsonPropertyName(\"a\\\"b\")] [Text] public string Title { get; set; } = \"\"; }\n" + Context
		);
		Message(ShouldReport(source, "EMAP005", LineOf(source, "[Index<Doc>"))).Should().Contain("field name");
	}

	[Test]
	[Arguments("Shards = 0", "Shards")]
	[Arguments("Shards = -2", "Shards")]
	[Arguments("Replicas = -3", "Replicas")]
	public void A_shard_or_replica_count_that_elasticsearch_would_reject_is_reported(string setting, string what)
	{
		var registration = "[Index<Doc>(Name = \"docs\", " + setting + ")]";
		var source = Source("namespace Demo;\n" + Doc + "[ElasticsearchMappingContext]\n" + registration + "\npublic static partial class Ctx;\n");
		Message(ShouldReport(source, "EMAP009", LineOf(source, registration))).Should().Contain(what);
	}

	[Test]
	[Arguments("Shards = -1, Replicas = -1")]
	[Arguments("Shards = 1, Replicas = 0")]
	[Arguments("Shards = 3, Replicas = 2")]
	public void The_unset_value_and_valid_counts_generate(string settings)
	{
		var source = Source("namespace Demo;\n" + Doc + "[ElasticsearchMappingContext]\n[Index<Doc>(Name = \"docs\", " + settings + ")]\npublic static partial class Ctx;\n");
		ShouldGenerateAndCompile(source, LanguageVersion.Latest);
	}

	[Test]
	[Arguments("BatchIndexDate")]
	[Arguments("LastUpdated")]
	public void A_date_stamp_property_that_is_not_a_date_is_reported(string attribute)
	{
		var source = Source(
			"namespace Demo;\npublic class Doc { [Id] [Keyword] public string Id { get; set; } = \"\"; [" + attribute + "] public string When { get; set; } = \"\"; }\n" + Context
		);
		var diagnostic = ShouldReport(source, "EMAP007", LineOf(source, "[Index<Doc>"));
		Message(diagnostic).Should().Contain(attribute).And.Contain("When");
	}

	[Test]
	[Arguments(LanguageVersion.CSharp10)]
	[Arguments(LanguageVersion.CSharp9)]
	[Arguments(LanguageVersion.CSharp8)]
	public void A_language_version_older_than_csharp_11_is_reported_instead_of_generating_code_that_does_not_compile(LanguageVersion version)
	{
		var source = Source("namespace Demo;\n" + Doc + Context);
		// the user's own code compiles with C# 10: file-scoped namespace is C# 10, so only the C# 9 and 8 runs have errors of their own
		var result = GeneratorHarness.Run(version, source);
		var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "EMAP008").Subject;
		Message(diagnostic).Should().Contain("C# 11");
		diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(LineOf(source, "public static partial class Ctx"));
		result.HintNames.Should().BeEmpty();
		result.CompilationErrors.Where(e => e.Location.SourceTree?.FilePath.Contains("/src/") == false).Should().BeEmpty();
	}

	[Test]
	public void Csharp_11_and_later_generate()
	{
		ShouldGenerateAndCompile(Source("namespace Demo;\n" + Doc + Context), LanguageVersion.CSharp11);
		ShouldGenerateAndCompile(Source("namespace Demo;\n" + Doc + Context), LanguageVersion.Latest);
	}
}
