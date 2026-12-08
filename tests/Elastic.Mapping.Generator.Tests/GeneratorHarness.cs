// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elastic.Mapping.Generator.Tests;

/// <summary>Runs <see cref="MappingSourceGenerator"/> over in-memory source with a real generator driver.</summary>
internal static class GeneratorHarness
{
	private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
	{
		var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
		var paths = trusted.Append(typeof(Elastic.Mapping.ElasticsearchMappingContextAttribute).Assembly.Location);
		return [.. paths.Distinct().Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
	});

	private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

	public static CSharpCompilation Compile(params string[] sources) =>
		CSharpCompilation.Create(
			"GeneratorInput",
			sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, ParseOptions, path: $"/src/File{i}.cs")),
			References.Value,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

	public static CSharpGeneratorDriver CreateDriver(bool trackSteps = false) =>
		CSharpGeneratorDriver.Create(
			[new MappingSourceGenerator().AsSourceGenerator()],
			parseOptions: ParseOptions,
			driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackSteps));

	public sealed record Result(
		Compilation Output,
		GeneratorDriverRunResult Run,
		ImmutableArray<Diagnostic> GeneratorDiagnostics,
		ImmutableArray<Diagnostic> CompilationErrors)
	{
		public IEnumerable<string> HintNames => Run.Results.SelectMany(r => r.GeneratedSources).Select(s => s.HintName);
		public string Source(string hintName) =>
			Run.Results.SelectMany(r => r.GeneratedSources).Single(s => s.HintName == hintName).SourceText.ToString();
	}

	public static Result Run(params string[] sources) => Run(Compile(sources));

	public static Result Run(Compilation compilation)
	{
		var driver = CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
		return new Result(output, driver.GetRunResult(), diagnostics, errors);
	}
}
