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

	public static CSharpCompilation Compile(params string[] sources) => Compile(ParseOptions, sources);

	public static CSharpCompilation Compile(CSharpParseOptions parseOptions, params string[] sources) =>
		CSharpCompilation.Create(
			"GeneratorInput",
			sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, parseOptions, path: $"/src/File{i}.cs")),
			References.Value,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

	public static CSharpGeneratorDriver CreateDriver(bool trackSteps = false, CSharpParseOptions? parseOptions = null) =>
		CSharpGeneratorDriver.Create(
			[new MappingSourceGenerator().AsSourceGenerator()],
			parseOptions: parseOptions ?? ParseOptions,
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

	/// <summary>Runs the generator over sources parsed with the given language version.</summary>
	public static Result Run(LanguageVersion languageVersion, params string[] sources)
	{
		var parseOptions = new CSharpParseOptions(languageVersion);
		return Run(Compile(parseOptions, sources), parseOptions);
	}

	public static Result Run(Compilation compilation, CSharpParseOptions? parseOptions = null)
	{
		var driver = CreateDriver(parseOptions: parseOptions).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
		var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
		return new Result(output, driver.GetRunResult(), diagnostics, errors);
	}
}
