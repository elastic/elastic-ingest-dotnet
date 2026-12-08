// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.CodeAnalysis;

namespace Elastic.Mapping.Generator.Diagnostics;

internal static class MappingDiagnostics
{
	/// <summary>
	/// EMAP001: <c>AddField</c> used on a property whose type is object or nested.
	/// The developer should use <c>AddProperty</c> instead.
	/// </summary>
	public static readonly DiagnosticDescriptor AddFieldOnObjectParent = new(
		"EMAP001",
		"Use AddProperty for object/nested sub-properties",
		"'{0}' is an object/nested field. Use AddProperty(\"{1}\", ...) instead of AddField to add sub-property '{2}'.",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>
	/// EMAP002: <c>AddProperty</c> used on a property whose type is a leaf (text, keyword, etc.).
	/// The developer should use <c>AddField</c> instead.
	/// </summary>
	public static readonly DiagnosticDescriptor AddPropertyOnLeafParent = new(
		"EMAP002",
		"Use AddField for multi-fields on leaf fields",
		"'{0}' is a '{3}' (leaf) field. Use AddField(\"{1}\", ...) instead of AddProperty to add multi-field '{2}'.",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP003: the mapping context, or a type that contains it, is not <c>partial</c>.</summary>
	public static readonly DiagnosticDescriptor ContextMustBePartial = new(
		"EMAP003",
		"A mapping context must be partial",
		"'{0}' must be declared partial: the generator adds the mappings to it",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP004: the mapping context is not a class.</summary>
	public static readonly DiagnosticDescriptor ContextMustBeClass = new(
		"EMAP004",
		"A mapping context must be a class",
		"'{0}' is a {1}: declare the mapping context as a static partial class",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP005: a name or value the generator copies into C# and JSON text contains a character that cannot be written there as it is.</summary>
	public static readonly DiagnosticDescriptor UnsupportedCharacter = new(
		"EMAP005",
		"A mapping name contains a character that cannot be generated",
		"'{0}' is not a valid {1}: a quote, a backslash or a control character cannot be written into the generated code",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP006: a document type is registered twice in one context without telling the registrations apart.</summary>
	public static readonly DiagnosticDescriptor DuplicateRegistration = new(
		"EMAP006",
		"A document type is registered twice in a mapping context",
		"'{0}' is registered more than once in '{1}': set a different Variant on each registration",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP007: a [Timestamp], [LastUpdated] or [BatchIndexDate] property that is not a date.</summary>
	public static readonly DiagnosticDescriptor UnsupportedDatePropertyType = new(
		"EMAP007",
		"Unsupported type for a date property",
		"[{0}] property '{1}' is a '{2}': it must be a DateTimeOffset or a DateTime (nullable or not)",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP008: the project's language version is older than the generated code needs.</summary>
	public static readonly DiagnosticDescriptor LanguageVersionTooLow = new(
		"EMAP008",
		"Elastic.Mapping needs C# 11",
		"The code generated for mapping context '{0}' needs C# 11 or later, this project uses C# {1}: set <LangVersion>11.0</LangVersion> or later",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>EMAP009: a shard or replica count that Elasticsearch would reject.</summary>
	public static readonly DiagnosticDescriptor InvalidShardCount = new(
		"EMAP009",
		"Invalid shard or replica count",
		"{0} is {1}: use {2}",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);
}
