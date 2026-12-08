// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elastic.Mapping.Generator.Tests;

public class CrossFileTests
{
	private const string Document = Sources.Usings + """
		namespace Demo;
		public class Article
		{
			[Id] [Keyword] public string Id { get; set; } = "";
			[Text] public string Title { get; set; } = "";
		}
		""";

	private const string Context = Sources.Usings + """
		namespace Demo;
		[ElasticsearchMappingContext]
		[Index<Article>(Name = "articles")]
		public static partial class DemoContext;
		""";

	[Test]
	public void Editing_the_document_type_in_another_file_regenerates_the_context()
	{
		var driver = GeneratorHarness.CreateDriver(trackSteps: true);
		var compilation = GeneratorHarness.Compile(Document, Context);
		driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
		var before = driver.GetRunResult().Results.Single().GeneratedSources.Single(s => s.HintName == "DemoContext.g.cs").SourceText.ToString();
		before.Should().NotContain("Subtitle");

		var edited = Document.Replace("[Text] public string Title { get; set; } = \"\";", "[Text] public string Title { get; set; } = \"\";\n[Keyword] public string Subtitle { get; set; } = \"\";");
		var newTree = CSharpSyntaxTree.ParseText(edited, (CSharpParseOptions)compilation.SyntaxTrees[0].Options, path: "/src/File0.cs");
		driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(compilation.ReplaceSyntaxTree(compilation.SyntaxTrees[0], newTree), out _, out _);
		var after = driver.GetRunResult().Results.Single().GeneratedSources.Single(s => s.HintName == "DemoContext.g.cs").SourceText.ToString();

		after.Should().Contain("Subtitle");
	}
}
