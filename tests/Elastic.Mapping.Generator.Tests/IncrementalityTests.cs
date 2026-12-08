// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>
/// Pins the incremental behaviour of the generator: a re-run after an edit that cannot change the output
/// must reuse every cached step, and an edit to one context must not regenerate another.
/// </summary>
internal static class Steps
{
	public const string ContextModel = "ContextModel";
	public const string EmissionModel = "EmissionModel";
	public const string AllModels = "AllModels";
	public const string Plans = "Plans";
	public const string ContextEmission = "ContextEmission";
}

public class IncrementalityTests
{
	private static (GeneratorRunResult First, GeneratorRunResult Second) RunTwice(string[] before, string[] after)
	{
		var driver = GeneratorHarness.CreateDriver(trackSteps: true);
		var compilation = GeneratorHarness.Compile(before);
		driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);
		var first = driver.GetRunResult().Results.Single();

		var edited = compilation;
		var trees = compilation.SyntaxTrees.ToArray();
		for (var i = 0; i < after.Length; i++)
		{
			if (i < trees.Length && trees[i].ToString() == after[i])
				continue;
			var newTree = CSharpSyntaxTree.ParseText(after[i], (CSharpParseOptions)trees[0].Options, path: $"/src/File{i}.cs");
			edited = i < trees.Length ? edited.ReplaceSyntaxTree(trees[i], newTree) : edited.AddSyntaxTrees(newTree);
		}

		for (var i = after.Length; i < trees.Length; i++)
			edited = edited.RemoveSyntaxTrees(trees[i]);

		driver = (CSharpGeneratorDriver)driver.RunGenerators(edited);
		var second = driver.GetRunResult().Results.Single();
		return (first, second);
	}

	private static List<IncrementalStepRunReason> Reasons(GeneratorRunResult run, string step) =>
		[.. run.TrackedSteps[step].SelectMany(s => s.Outputs).Select(o => o.Reason)];

	private static List<IncrementalStepRunReason> OutputReasons(GeneratorRunResult run) =>
		[.. run.TrackedOutputSteps.SelectMany(kv => kv.Value).SelectMany(s => s.Outputs).Select(o => o.Reason)];

	private static bool IsReused(IncrementalStepRunReason reason) =>
		reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged;

	[Test]
	public void Unrelated_new_file_reuses_every_step()
	{
		var (_, second) = RunTwice([Sources.Basic], [Sources.Basic, "namespace Other; public class Unrelated { public int X { get; set; } }"]);

		Reasons(second, Steps.ContextModel).Should().OnlyContain(r => IsReused(r));
		Reasons(second, Steps.AllModels).Should().OnlyContain(r => IsReused(r));
		OutputReasons(second).Should().NotBeEmpty().And.OnlyContain(r => IsReused(r));
	}

	[Test]
	public void Comment_and_whitespace_edit_in_the_context_file_reuses_the_emission()
	{
		var (_, second) = RunTwice([Sources.Basic], ["// a new comment\n\n" + Sources.Basic + "\n\n"]);

		Reasons(second, Steps.EmissionModel).Should().OnlyContain(r => IsReused(r));
		Reasons(second, Steps.AllModels).Should().OnlyContain(r => IsReused(r));
		OutputReasons(second).Should().NotBeEmpty().And.OnlyContain(r => IsReused(r));
	}

	[Test]
	public void Moving_a_configure_method_down_the_file_regenerates_nothing_but_the_diagnostics()
	{
		var (_, second) = RunTwice([Sources.Misuse], ["// shifts every offset\n\n\n" + Sources.Misuse]);

		Reasons(second, Steps.EmissionModel).Should().OnlyContain(r => IsReused(r));
		Reasons(second, Steps.AllModels).Should().OnlyContain(r => IsReused(r));
		second.Diagnostics.Select(d => d.Id).Order().Should().Equal("EMAP001", "EMAP002");
		second.Diagnostics.Should().OnlyContain(d => d.Location.GetLineSpan().StartLinePosition.Line >= 3);
	}

	[Test]
	public void Editing_one_context_does_not_re_analyse_the_other()
	{
		var (first, second) = RunTwice([Sources.Basic, Sources.Second], [Sources.Basic, Sources.Second.Replace("Name = \"products\"", "Name = \"products-v2\"")]);

		var firstByHint = first.GeneratedSources.ToDictionary(s => s.HintName, s => s.SourceText.ToString());
		var secondByHint = second.GeneratedSources.ToDictionary(s => s.HintName, s => s.SourceText.ToString());
		secondByHint["ShopContext.g.cs"].Should().NotBe(firstByHint["ShopContext.g.cs"]);
		secondByHint["DemoContext.g.cs"].Should().Be(firstByHint["DemoContext.g.cs"]);

		var reasons = Reasons(second, Steps.EmissionModel);
		reasons.Should().HaveCount(2);
		reasons.Count(IsReused).Should().Be(1, "the untouched context's model is reused");
		reasons.Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1);
	}

	[Test]
	public void Editing_one_context_emits_only_that_context()
	{
		var (first, second) = RunTwice([Sources.Basic, Sources.Second], [Sources.Basic, Sources.Second.Replace("Name = \"products\"", "Name = \"products-v2\"")]);

		Reasons(second, Steps.Plans).Should().OnlyContain(r => IsReused(r), "no context claimed anything else");
		var emissions = Reasons(second, Steps.ContextEmission);
		emissions.Should().HaveCount(2);
		emissions.Count(IsReused).Should().Be(1);
		emissions.Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1);

		// The emission is a source output of its own: the untouched context's output is not re-run, the edited one is.
		OutputReasons(second).Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1);
		OutputReasons(second).Count(IsReused).Should().BeGreaterThan(0);
		second.GeneratedSources.Select(s => s.HintName).Order().Should().Equal(first.GeneratedSources.Select(s => s.HintName).Order());
	}

	[Test]
	public void Adding_a_context_that_claims_nothing_shared_leaves_the_others_cached()
	{
		var (_, second) = RunTwice([Sources.Basic], [Sources.Basic, Sources.Second]);

		var emissions = Reasons(second, Steps.ContextEmission);
		emissions.Should().HaveCount(2);
		emissions.Count(IsReused).Should().Be(1, "DemoContext is untouched and its plan did not change");
		emissions.Count(r => r == IncrementalStepRunReason.New).Should().Be(1);
	}

	[Test]
	public void Editing_the_context_that_does_not_host_a_shared_nested_builder_leaves_the_host_cached()
	{
		var (_, second) = RunTwice(
			[Sources.SharedMetaTypes, Sources.SharedMetaAlpha, Sources.SharedMetaBeta],
			[Sources.SharedMetaTypes, Sources.SharedMetaAlpha, Sources.SharedMetaBeta.Replace("Name = \"beta\"", "Name = \"beta-v2\"")]
		);

		var emissions = Reasons(second, Steps.ContextEmission);
		emissions.Count(IsReused).Should().Be(1, "AlphaContext hosts MetaNestedBuilder and neither its model nor its plan changed");
		emissions.Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1);
	}

	[Test]
	public void Removing_the_context_that_hosts_a_shared_nested_builder_moves_the_builder_to_the_other()
	{
		var (first, second) = RunTwice(
			[Sources.SharedMetaTypes, Sources.SharedMetaAlpha, Sources.SharedMetaBeta],
			[Sources.SharedMetaTypes, Sources.SharedMetaBeta]
		);

		first.GeneratedSources.Single(s => s.HintName == "AlphaContext.AlphaDocMappingsExtensions.g.cs").SourceText.ToString().Should().Contain("class MetaNestedBuilder");
		first.GeneratedSources.Single(s => s.HintName == "BetaContext.BetaDocMappingsExtensions.g.cs").SourceText.ToString().Should().NotContain("class MetaNestedBuilder");
		second.GeneratedSources.Single(s => s.HintName == "BetaContext.BetaDocMappingsExtensions.g.cs").SourceText.ToString().Should().Contain("class MetaNestedBuilder");
		Reasons(second, Steps.ContextEmission).Should().Contain(IncrementalStepRunReason.Modified).And.HaveCount(2, "the surviving context's emission changed; the removed one is reported as removed");
	}

	[Test]
	public void Moving_the_ai_enrichment_down_the_file_moves_the_diagnostic_and_regenerates_nothing()
	{
		var (_, second) = RunTwice([Sources.DuplicateAi], ["// shifts every offset\n\n\n" + Sources.DuplicateAi]);

		Reasons(second, Steps.ContextEmission).Should().OnlyContain(r => IsReused(r));
		OutputReasons(second).Count(r => r == IncrementalStepRunReason.Modified).Should().Be(1, "only the diagnostic changed");
		var diagnostic = second.Diagnostics.Single(d => d.Id == "ELASTIC001");
		diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().BeGreaterThan(Sources.DuplicateAi.Split('\n').Length - 3);
	}

	[Test]
	public void Pipeline_values_hold_no_roslyn_objects()
	{
		var (first, _) = RunTwice([Sources.Basic, Sources.Misuse], [Sources.Basic, Sources.Misuse]);

		var offenders = new List<string>();
		foreach (var (stepName, steps) in first.TrackedSteps.Where(kv => kv.Key is "ContextModel" or "EmissionModel" or "AllModels" or "Plans" or "ContextEmission" or "Anchors" or "MisuseFindings" or "AiEnrichments"))
			foreach (var step in steps)
				foreach (var (value, _) in step.Outputs)
					Visit(stepName, value, new HashSet<object>(ReferenceEqualityComparer.Instance), offenders, 0);

		offenders.Should().BeEmpty();
		first.TrackedSteps.Keys.Should().Contain(["ContextModel", "EmissionModel", "AllModels", "Plans", "ContextEmission", "Anchors", "MisuseFindings", "AiEnrichments"]);
	}

	private static void Visit(string step, object? value, HashSet<object> seen, List<string> offenders, int depth)
	{
		if (value is null || depth > 8 || !seen.Add(value))
			return;
		if (value is ISymbol or Compilation or SyntaxTree or SyntaxNode or SemanticModel or Location or Diagnostic)
		{
			offenders.Add($"{step}: {value.GetType().Name}");
			return;
		}

		var type = value.GetType();
		if (type.IsPrimitive || value is string || type.IsEnum)
			return;
		if (value is IEnumerable items)
		{
			foreach (var item in items)
				Visit(step, item, seen, offenders, depth + 1);
			return;
		}
		if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
		{
			Visit(step, type.GetProperty("Key")!.GetValue(value), seen, offenders, depth + 1);
			Visit(step, type.GetProperty("Value")!.GetValue(value), seen, offenders, depth + 1);
			return;
		}
		foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
			Visit(step, field.GetValue(value), seen, offenders, depth + 1);
	}
}
