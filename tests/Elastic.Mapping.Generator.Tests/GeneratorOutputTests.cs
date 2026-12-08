// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elastic.Mapping.Generator.Tests;

public class GeneratorOutputTests
{
	[Test]
	public void Basic_context_emits_sources_that_compile()
	{
		var result = GeneratorHarness.Run(Sources.Basic);

		result.GeneratorDiagnostics.Should().BeEmpty();
		result.HintNames.Should().Contain("DemoContext.g.cs");
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors));
	}

	[Test]
	public void Two_contexts_emit_separate_files()
	{
		var result = GeneratorHarness.Run(Sources.Basic, Sources.Second);

		result.HintNames.Should().Contain(["DemoContext.g.cs", "ShopContext.g.cs"]);
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors));
	}

	[Test]
	public void Output_is_deterministic()
	{
		var a = GeneratorHarness.Run(Sources.Basic, Sources.Second);
		var b = GeneratorHarness.Run(Sources.Second, Sources.Basic);

		a.HintNames.OrderBy(x => x).Should().Equal(b.HintNames.OrderBy(x => x));
		foreach (var name in a.HintNames)
			a.Source(name).Should().Be(b.Source(name), name);
	}

	[Test]
	public void No_context_attribute_emits_nothing()
	{
		var result = GeneratorHarness.Run("namespace Demo; public partial class Plain { }");

		result.HintNames.Should().BeEmpty();
		result.GeneratorDiagnostics.Should().BeEmpty();
	}

	[Test]
	public void Non_partial_context_does_not_throw()
	{
		var source = Sources.Basic.Replace("static partial class", "static class");
		var result = GeneratorHarness.Run(source);

		result.Run.Results.Single().Exception.Should().BeNull();
		result.HintNames.Should().BeEmpty();
	}

	[Test]
	[Arguments("[ElasticsearchMappingContext] public static partial class C;")]
	[Arguments("[ElasticsearchMappingContext] [Index<Missing>] public static partial class C;")]
	[Arguments("[ElasticsearchMappingContext(JsonContext = typeof(Nope))] [Index<object>] public static partial class C;")]
	[Arguments("[ElasticsearchMappingContext] [Index<int>(Name = \"x\")] public static partial class C;")]
	public void Malformed_input_does_not_throw(string declaration)
	{
		var result = GeneratorHarness.Run(Sources.Usings + "namespace Demo;\n" + declaration);

		result.Run.Results.Single().Exception.Should().BeNull();
	}

	[Test]
	public void Misuse_reports_EMAP001_and_EMAP002_at_the_call()
	{
		var result = GeneratorHarness.Run(Sources.Misuse);

		var diagnostics = result.GeneratorDiagnostics.Where(d => d.Id.StartsWith("EMAP", StringComparison.Ordinal)).OrderBy(d => d.Id).ToList();
		diagnostics.Select(d => d.Id).Should().Equal("EMAP001", "EMAP002");
		diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Error);
		var text = Sources.Misuse;
		diagnostics.Should().OnlyContain(d => d.Location.GetLineSpan().Path == "/src/File0.cs");
		text.Substring(diagnostics[0].Location.SourceSpan.Start, diagnostics[0].Location.SourceSpan.Length).Should().Contain("meta.extra");
		text.Substring(diagnostics[1].Location.SourceSpan.Start, diagnostics[1].Location.SourceSpan.Length).Should().Contain("name.sub");
	}

	[Test]
	public void Correct_AddProperty_and_AddField_report_nothing()
	{
		var result = GeneratorHarness.Run(Sources.Valid);

		result.GeneratorDiagnostics.Should().BeEmpty();
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors));
	}

	[Test]
	public void Duplicate_ai_enrichment_across_contexts_reports_ELASTIC001()
	{
		var result = GeneratorHarness.Run(Sources.DuplicateAi);

		var diagnostic = result.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "ELASTIC001").Subject;
		diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
		diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("Page");
	}

	[Test]
	public void Duplicate_ai_enrichment_is_reported_at_the_attribute_of_the_context_that_repeats_it()
	{
		var result = GeneratorHarness.Run(Sources.DuplicateAi);

		var diagnostic = result.GeneratorDiagnostics.Single(d => d.Id == "ELASTIC001");
		diagnostic.Location.Kind.Should().NotBe(LocationKind.None, "a diagnostic without a location cannot be navigated to in the IDE");

		var lines = Sources.DuplicateAi.Split('\n');
		var expectedLine = Array.FindLastIndex(lines, l => l.StartsWith("[AiEnrichment<Page>", StringComparison.Ordinal));
		var span = diagnostic.Location.GetLineSpan();
		span.Path.Should().Be("/src/File0.cs");
		span.StartLinePosition.Line.Should().Be(expectedLine);
		const string attribute = "AiEnrichment<Page>(Role = \"r\", MatchField = \"url\")";
		diagnostic.Location.SourceSpan.Start.Should().Be(Sources.DuplicateAi.LastIndexOf(attribute, StringComparison.Ordinal));
		diagnostic.Location.SourceSpan.Length.Should().Be(attribute.Length);
		diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("ContextB");
	}

	[Test]
	public void Single_ai_enrichment_reports_nothing()
	{
		var result = GeneratorHarness.Run(Sources.DuplicateAi.Replace("[AiEnrichment<Page>(Role = \"r\", MatchField = \"url\")]\npublic static partial class ContextB", "public static partial class ContextB"));

		result.GeneratorDiagnostics.Should().BeEmpty();
	}

	[Test]
	public void Same_named_contexts_in_different_namespaces_do_not_collide()
	{
		var result = GeneratorHarness.Run(Sources.Basic, Sources.Basic.Replace("namespace Demo;", "namespace Other;"));

		result.Run.Results.Single().Exception.Should().BeNull();
		result.HintNames.Should().OnlyHaveUniqueItems().And.HaveCountGreaterThan(2);
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors));
	}

	[Test]
	public void Misuse_diagnostics_point_at_the_call_not_at_line_one()
	{
		var result = GeneratorHarness.Run(Sources.Misuse);

		var lines = Sources.Misuse.Split('\n');
		foreach (var d in result.GeneratorDiagnostics.Where(d => d.Id.StartsWith("EMAP", StringComparison.Ordinal)))
		{
			var span = d.Location.GetLineSpan().Span;
			span.Start.Line.Should().BeGreaterThan(0);
			lines[span.Start.Line].Substring(span.Start.Character, span.End.Character - span.Start.Character).Should().StartWith("\"").And.EndWith("\"");
		}
	}
}
