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
	SourceLocationModel? AiEnrichmentLocation = null
)
{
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
			TypeRegistrations = TypeRegistrations.Select(
				r =>
					r with
					{
						MisuseFindings = default
					}
			).ToImmutableArray()
		};
}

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
