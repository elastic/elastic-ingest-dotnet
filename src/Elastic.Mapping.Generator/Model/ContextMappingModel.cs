// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Elastic.Mapping.Generator.Model;

/// <summary>
/// Represents a complete mapping context with all registered types.
/// </summary>
internal sealed record ContextMappingModel(
	string Namespace,
	string ContextTypeName,
	StjContextConfig? StjConfig,
	EquatableArray<TypeRegistration> TypeRegistrations,
	AiEnrichmentModel? AiEnrichment = null,
	/// <summary>Where <c>[AiEnrichment&lt;T&gt;]</c> is applied, for ELASTIC001. A source offset, so it stays out of the emission model.</summary>
	SourceLocationModel? AiEnrichmentLocation = null,
	/// <summary>The types the context is nested in, outermost first. Each is re-declared <c>partial</c> around the generated code.</summary>
	EquatableArray<ContainingTypeModel> ContainingTypes = default,
	/// <summary>What stops the generator from emitting this context. A context with problems emits nothing, the problems are reported instead.</summary>
	EquatableArray<ContextProblem> Problems = default,
	/// <summary>Where the context is declared, for diagnostics about the context as a whole. A source offset, so it stays out of the emission model.</summary>
	SourceLocationModel? ContextLocation = null
)
{
	/// <summary>The simple name of the context class: <see cref="ContextTypeName"/> is the dotted path from the outermost containing type.</summary>
	public string ContextClassName => ContextTypeName.Substring(ContextTypeName.LastIndexOf('.') + 1);

	/// <summary>
	/// The misuse findings of every registration. They carry source offsets, so they stay out of the model that
	/// drives code emission: moving a method down a file must not regenerate the context.
	/// </summary>
	public EquatableArray<MappingMisuseFinding> AllMisuseFindings => TypeRegistrations.SelectMany(r => r.MisuseFindings.AsImmutableArray()).ToImmutableArray();

	/// <summary>This model with the source offsets removed, for the emission pipeline.</summary>
	public ContextMappingModel WithoutSourceLocations() =>
		this with
		{
			AiEnrichmentLocation = null,
			ContextLocation = null,
			Problems = Problems.Select(
				p =>
					p with
					{
						Location = null
					}
			).ToImmutableArray(),
			TypeRegistrations = TypeRegistrations.Select(
				r =>
					r with
					{
						MisuseFindings = default
					}
			).ToImmutableArray()
		};
}

/// <summary>A type that contains the mapping context: its keyword (<c>class</c>, <c>struct</c>, <c>record</c>...) and name.</summary>
internal sealed record ContainingTypeModel(string Keyword, string Name);

/// <summary>A reason not to emit a context, with the values of its diagnostic.</summary>
internal sealed record ContextProblem(string Id, string Arg0, string Arg1, string Arg2, SourceLocationModel? Location);

/// <summary>A source span as plain values, so a diagnostic location can travel through the pipeline without a syntax tree.</summary>
internal sealed record SourceLocationModel(string FilePath, int SpanStart, int SpanLength, int StartLine, int StartCharacter, int EndLine, int EndCharacter)
{
	public static SourceLocationModel? From(Location? location)
	{
		if (location is not { IsInSource: true })
			return null;

		var span = location.GetLineSpan();
		return new SourceLocationModel(
			span.Path,
			location.SourceSpan.Start,
			location.SourceSpan.Length,
			span.StartLinePosition.Line,
			span.StartLinePosition.Character,
			span.EndLinePosition.Line,
			span.EndLinePosition.Character
		);
	}

	public Location ToLocation() =>
		Location.Create(
			FilePath,
			new TextSpan(SpanStart, SpanLength),
			new LinePositionSpan(new LinePosition(StartLine, StartCharacter), new LinePosition(EndLine, EndCharacter))
		);
}

/// <summary>
/// Identifies the base type to which analysis-component keys are anchored.
/// When analysis is discovered via delegation to a shared factory, the keys are emitted
/// once under this base type's name so generic code constrained on the base can reference them.
/// </summary>
internal sealed record AnalysisAnchorModel(string Name, string Namespace, string FullyQualifiedName);

/// <summary>
/// Represents a single type registration within a context (via [Entity&lt;T&gt;]).
/// </summary>
internal sealed record TypeRegistration(
	string TypeName,
	string TypeFullyQualifiedName,
	TypeMappingModel TypeModel,
	IndexConfigModel? IndexConfig,
	DataStreamConfigModel? DataStreamConfig,
	EntityConfigModel EntityConfig,
	IngestPropertyModel IngestProperties,
	string? ConfigurationClassName,
	string? ConfigureAnalysisReference,
	bool HasConfigureMappings,
	/// <summary>
	/// When set, a context-level static method reference for ConfigureMappings (legacy path).
	/// When null and <see cref="HasConfigureMappings"/> is true, the interface path is used.
	/// </summary>
	string? ContextConfigureMappingsReference,
	AnalysisComponentsModel AnalysisComponents,
	string? Variant = null,
	string? IndexSettingsReference = null,
	/// <summary>
	/// Compile-time misuse findings for AddField/AddProperty in ConfigureMappings.
	/// Reported as EMAP001 / EMAP002 diagnostics.
	/// </summary>
	EquatableArray<MappingMisuseFinding> MisuseFindings = default,
	/// <summary>
	/// When non-null, analysis was discovered via delegation to a shared factory and the keys
	/// should be emitted once anchored to this base type rather than per concrete context.
	/// Per-context <c>{ResolverName}Analysis</c> emission is suppressed in favour of the
	/// shared <c>{AnchorName}Analysis</c> accessor.
	/// </summary>
	AnalysisAnchorModel? AnalysisAnchor = null
)
{
	/// <summary>
	/// The resolved property/resolver name: TypeName + Variant suffix (if any).
	/// </summary>
	public string ResolverName => string.IsNullOrEmpty(Variant) ? TypeName : $"{TypeName}{Variant}";

	/// <summary>
	/// True when <c>AiIndex = true</c> is set on the [Index] or [DataStream] attribute.
	/// </summary>
	public bool AiIndex => (IndexConfig?.AiIndex ?? false) || (DataStreamConfig?.AiIndex ?? false);
}
