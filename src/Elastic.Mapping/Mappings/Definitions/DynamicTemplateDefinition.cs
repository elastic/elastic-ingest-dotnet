// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Mappings.Definitions;

/// <summary>A dynamic template definition.</summary>
/// <param name="Name">The template name; it must be unique in the mapping.</param>
/// <param name="Match">A field name pattern (<c>*_id</c>) a new field must match.</param>
/// <param name="Unmatch">A field name pattern that excludes a field that <c>Match</c> matched.</param>
/// <param name="PathMatch">A pattern on the full dotted path (<c>user.*</c>) a new field must match.</param>
/// <param name="PathUnmatch">A pattern on the full dotted path that excludes a field that <c>PathMatch</c> matched.</param>
/// <param name="MatchMappingType">The type Elasticsearch detects for the new value (<c>string</c>, <c>long</c>, <c>double</c>, <c>boolean</c>, <c>date</c>, <c>object</c>, <c>binary</c>, or <c>*</c>).</param>
/// <param name="MatchPattern">How <c>Match</c> is read: <c>simple</c> (wildcards, the default) or <c>regex</c>.</param>
/// <param name="Mapping">The mapping given to a field that matches.</param>
public sealed record DynamicTemplateDefinition(
	string Name,
	string? Match = null,
	string? Unmatch = null,
	string? PathMatch = null,
	string? PathUnmatch = null,
	string? MatchMappingType = null,
	string? MatchPattern = null,
	IFieldDefinition? Mapping = null
)
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	public JsonObject ToJson()
	{
		var template = new JsonObject();

		if (Match != null)
			template["match"] = Match;

		if (Unmatch != null)
			template["unmatch"] = Unmatch;

		if (PathMatch != null)
			template["path_match"] = PathMatch;

		if (PathUnmatch != null)
			template["path_unmatch"] = PathUnmatch;

		if (MatchMappingType != null)
			template["match_mapping_type"] = MatchMappingType;

		if (MatchPattern != null)
			template["match_pattern"] = MatchPattern;

		if (Mapping != null)
			template["mapping"] = Mapping.ToJson();

		return new JsonObject
		{
			[Name] = template
		};
	}
}
