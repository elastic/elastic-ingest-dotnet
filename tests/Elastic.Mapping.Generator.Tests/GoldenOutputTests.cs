// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>
/// Pins the exact text the generator emits. A change to the generator that alters the output of these inputs fails the
/// test until the golden files in <c>Golden/</c> are rewritten (<c>SNAPSHOT_ACCEPT=1 dotnet test</c>) and the diff is read.
/// </summary>
public class GoldenOutputTests
{
	/// <summary>Every per-property option of Text, Keyword and Date, written in an order unlike the one the generator emits.</summary>
	private const string Options = Sources.Usings + """
		namespace Demo;

		public class Tagged
		{
			[Id] [Keyword(Index = false, DocValues = false, IgnoreAbove = 256, Normalizer = "lower")] public string Id { get; set; } = "";
			[Text(Index = false, Norms = false, SearchAnalyzer = "standard", Analyzer = "english")] public string Body { get; set; } = "";
			[Date(DocValues = false, Format = "strict_date_optional_time")] public System.DateTimeOffset Created { get; set; }
		}

		[ElasticsearchMappingContext]
		[Index<Tagged>(Name = "tagged")]
		public static partial class TaggedContext;
		""";

	/// <summary>Two contexts that both map a document holding the same nested type: one of them hosts the shared builder.</summary>
	private const string SharedNested = Sources.Usings + """
		namespace Demo;

		public class Meta { [Keyword] public string Key { get; set; } = ""; [Text] public string Value { get; set; } = ""; }

		public class First { [Id] [Keyword] public string Id { get; set; } = ""; [Object] public Meta Meta { get; set; } = new(); }
		public class Second { [Id] [Keyword] public string Id { get; set; } = ""; [Object] public Meta Meta { get; set; } = new(); }

		[ElasticsearchMappingContext]
		[Index<First>(Name = "first")]
		public static partial class BetaContext;

		[ElasticsearchMappingContext]
		[Index<Second>(Name = "second")]
		public static partial class AlphaContext;
		""";

	[Test]
	public void Property_options_are_emitted_in_the_order_of_the_generator() => Verify("options", Options);

	[Test]
	public void Shared_nested_builder_is_hosted_by_the_first_context_in_name_order() => Verify("shared-nested", SharedNested);

	[Test]
	public void Basic_context() => Verify("basic", Sources.Basic);

	private static void Verify(string name, params string[] sources)
	{
		var result = GeneratorHarness.Run(sources);
		result.CompilationErrors.Should().BeEmpty(string.Join("\n", result.CompilationErrors));

		var actual = new StringBuilder();
		foreach (var hint in result.HintNames.OrderBy(h => h, StringComparer.Ordinal))
			actual.Append("//// ").Append(hint).Append(" ////\n").Append(result.Source(hint).Replace("\r\n", "\n")).Append('\n');

		var path = Path.Combine(FindRoot(), "tests", "Elastic.Mapping.Generator.Tests", "Golden", name + ".golden.txt");
		var expected = File.Exists(path) ? File.ReadAllText(path).Replace("\r\n", "\n") : null;
		if (expected == actual.ToString())
			return;

		if (Environment.GetEnvironmentVariable("SNAPSHOT_ACCEPT") == "1")
		{
			File.WriteAllText(path, actual.ToString());
			return;
		}
		throw new InvalidOperationException($"The generator output for '{name}' is not {path}. Run the tests with SNAPSHOT_ACCEPT=1 to rewrite it, then read the diff.");
	}

	private static string FindRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
			dir = dir.Parent;
		return dir?.FullName ?? throw new InvalidOperationException("global.json was not found above " + AppContext.BaseDirectory);
	}
}
