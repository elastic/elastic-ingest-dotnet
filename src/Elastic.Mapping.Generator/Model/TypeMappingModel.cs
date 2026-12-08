// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;

namespace Elastic.Mapping.Generator.Model;

/// <summary>
/// Represents a type's complete mapping information extracted from source.
/// Must be equatable for incremental generator caching.
/// </summary>
internal sealed record TypeMappingModel(
	string Namespace,
	string TypeName,
	bool IsPartial,
	IndexConfigModel? IndexConfig,
	DataStreamConfigModel? DataStreamConfig,
	EquatableArray<PropertyMappingModel> Properties,
	EquatableArray<string> ContainingTypes,
	AnalysisComponentsModel AnalysisComponents,
	bool HasConfigureAnalysis,
	bool HasConfigureMappings,
	string? MappingsBuilderTypeName,
	/// <summary>False when the type, or a type that contains it, is not public: the extension methods generated for it cannot be public either.</summary>
	bool IsPublic = true
)
{
	public string FullTypeName => ContainingTypes.Length > 0 ? $"{string.Join(".", ContainingTypes)}.{TypeName}" : TypeName;

	public string FullyQualifiedName => string.IsNullOrEmpty(Namespace) ? FullTypeName : $"{Namespace}.{FullTypeName}";
}

/// <summary>
/// Represents [Index] attribute configuration.
/// </summary>
internal sealed record IndexConfigModel(
	string? Name,
	string? NameTemplate,
	string? WriteAlias,
	string? ReadAlias,
	string? DatePattern,
	int Shards,
	int Replicas,
	string? RefreshInterval,
	bool Dynamic,
	string? MappingVersion = null,
	bool MappingVersionFromAssembly = false,
	bool AiIndex = false
);

/// <summary>
/// Represents [DataStream] or [WiredStream] attribute configuration.
/// </summary>
internal sealed record DataStreamConfigModel(
	string Type,
	string Dataset,
	string? Namespace,
	string? MappingVersion = null,
	bool MappingVersionFromAssembly = false,
	bool AiIndex = false
)
{
	public string? FullName => Namespace != null ? $"{Type}-{Dataset}-{Namespace}" : null;
	public string SearchPattern => $"{Type}-{Dataset}-*";
}

/// <summary>
/// Represents the entity target and data stream mode inferred from the attribute type.
/// </summary>
internal sealed record EntityConfigModel(string EntityTarget, string DataStreamMode, string WiredStreamIngestEndpoint = "Logs");

/// <summary>
/// Tracks which properties have [Id], [ContentHash], [Timestamp], [BatchIndexDate], [LastUpdated] attributes.
/// </summary>
internal sealed record IngestPropertyModel(
	string? IdPropertyName,
	string? IdPropertyType,
	string? ContentHashPropertyName,
	string? ContentHashPropertyType,
	string? ContentHashFieldName,
	string? TimestampPropertyName,
	string? TimestampPropertyType,
	string? BatchIndexDatePropertyName,
	string? BatchIndexDateFieldName,
	string? LastUpdatedPropertyName,
	string? LastUpdatedFieldName,
	string? BatchIndexDatePropertyType = null,
	string? LastUpdatedPropertyType = null,
	/// <summary>True when the [Id] property is a value type that is not nullable (an int, a Guid): <c>?.ToString()</c> does not compile on it.</summary>
	bool IdIsNonNullableValueType = false,
	bool ContentHashIsNonNullableValueType = false
)
{
	/// <summary>The properties the generator assigns a date to, with attribute name, property name and type. A [Timestamp] of another type is read as no timestamp.</summary>
	public IEnumerable<(string Attribute, string Property, string Type)> DateProperties()
	{
		if (BatchIndexDatePropertyName != null && BatchIndexDatePropertyType != null)
			yield return ("BatchIndexDate", BatchIndexDatePropertyName, BatchIndexDatePropertyType);
		if (LastUpdatedPropertyName != null && LastUpdatedPropertyType != null)
			yield return ("LastUpdated", LastUpdatedPropertyName, LastUpdatedPropertyType);
	}
}
