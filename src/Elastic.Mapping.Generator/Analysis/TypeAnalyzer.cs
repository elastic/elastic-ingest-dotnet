// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;
using System.Text;
using Elastic.Mapping.Generator.Model;
using Microsoft.CodeAnalysis;

namespace Elastic.Mapping.Generator.Analysis;

/// <summary>
/// Analyzes type symbols to extract mapping information.
/// </summary>
internal static class TypeAnalyzer
{
	private const string JsonPropertyNameAttributeName = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
	private const string JsonIgnoreAttributeName = "System.Text.Json.Serialization.JsonIgnoreAttribute";

	// Field type attribute names
	private const string TextAttributeName = "Elastic.Mapping.TextAttribute";
	private const string KeywordAttributeName = "Elastic.Mapping.KeywordAttribute";
	private const string DateAttributeName = "Elastic.Mapping.DateAttribute";
	private const string LongAttributeName = "Elastic.Mapping.LongAttribute";
	private const string IntegerAttributeName = "Elastic.Mapping.IntegerAttribute";
	private const string ShortAttributeName = "Elastic.Mapping.ShortAttribute";
	private const string ByteAttributeName = "Elastic.Mapping.ByteAttribute";
	private const string FloatAttributeName = "Elastic.Mapping.FloatAttribute";
	private const string HalfFloatAttributeName = "Elastic.Mapping.HalfFloatAttribute";
	private const string ScaledFloatAttributeName = "Elastic.Mapping.ScaledFloatAttribute";
	private const string UnsignedLongAttributeName = "Elastic.Mapping.UnsignedLongAttribute";
	private const string DateNanosAttributeName = "Elastic.Mapping.DateNanosAttribute";
	private const string BinaryAttributeName = "Elastic.Mapping.BinaryAttribute";
	private const string DoubleAttributeName = "Elastic.Mapping.DoubleAttribute";
	private const string BooleanAttributeName = "Elastic.Mapping.BooleanAttribute";
	private const string NestedAttributeName = "Elastic.Mapping.NestedAttribute";
	private const string ObjectAttributeName = "Elastic.Mapping.ObjectAttribute";
	private const string IpAttributeName = "Elastic.Mapping.IpAttribute";
	private const string GeoPointAttributeName = "Elastic.Mapping.GeoPointAttribute";
	private const string GeoShapeAttributeName = "Elastic.Mapping.GeoShapeAttribute";
	private const string CompletionAttributeName = "Elastic.Mapping.CompletionAttribute";
	private const string DenseVectorAttributeName = "Elastic.Mapping.DenseVectorAttribute";
	private const string SemanticTextAttributeName = "Elastic.Mapping.SemanticTextAttribute";
	private const string FlattenedAttributeName = "Elastic.Mapping.FlattenedAttribute";

	/// <summary>
	/// Analyzes a type for mapping, using optional STJ configuration for naming and enum inference.
	/// Used by the context-based pipeline.
	/// </summary>
	public static TypeMappingModel? Analyze(
		INamedTypeSymbol typeSymbol,
		StjContextConfig? stjConfig,
		IndexConfigModel? indexConfig,
		DataStreamConfigModel? dataStreamConfig,
		CancellationToken ct
	)
	{
		ct.ThrowIfCancellationRequested();

		var properties = GetProperties(typeSymbol, stjConfig, ct);

		// Detect Configure* methods on the type itself (fallback for types that still have them)
		var (hasConfigureAnalysis, hasConfigureMappings, mappingsBuilderTypeName) = DetectConfigureMethods(typeSymbol);

		// Parse analysis components if the type has ConfigureAnalysis
		var analysisComponents = hasConfigureAnalysis ? ConfigureAnalysisParser.Parse(typeSymbol, ct) : AnalysisComponentsModel.Empty;

		return new TypeMappingModel(
			typeSymbol.ContainingNamespace?.ToDisplayString() ?? string.Empty,
			typeSymbol.Name,
			false, // isPartial not relevant for context-based types
			indexConfig,
			dataStreamConfig,
			properties,
			ImmutableArray<string>.Empty, // No containing types for context-registered types
			analysisComponents,
			hasConfigureAnalysis,
			hasConfigureMappings,
			mappingsBuilderTypeName
		);
	}

	/// <summary>
	/// Entry-point overload: walks the full base-type chain (most-derived first, up to <c>object</c>).
	/// Properties declared on the registered type itself get <c>null</c> declaring-type fields;
	/// properties from base types are stamped with the declaring type's identity.
	/// </summary>
	private static ImmutableArray<PropertyMappingModel> GetProperties(INamedTypeSymbol typeSymbol, StjContextConfig? stjConfig, CancellationToken ct)
	{
		var builder = ImmutableArray.CreateBuilder<PropertyMappingModel>();

		// Track names already added so most-derived-wins for overridden/shadowed properties.
		var seenPropertyNames = new HashSet<string>(StringComparer.Ordinal);

		var currentType = typeSymbol;
		while (currentType != null && currentType.SpecialType == SpecialType.None)
		{
			ct.ThrowIfCancellationRequested();

			// Determine whether properties at this level are "own" (same as registered type) or inherited.
			var isRegisteredType = SymbolEqualityComparer.Default.Equals(currentType, typeSymbol);

			foreach (var member in currentType.GetMembers())
			{
				ct.ThrowIfCancellationRequested();

				if (member is not IPropertySymbol property)
					continue;

				if (property.DeclaredAccessibility != Accessibility.Public)
					continue;

				if (property.IsStatic || property.IsIndexer)
					continue;

				if (IsConfigureElasticsearchProperty(property))
					continue;

				// IgnoreReadOnlyProperties: skip properties with no setter
				if (stjConfig?.IgnoreReadOnlyProperties == true && property.SetMethod == null && !property.IsReadOnly)
					continue;
				if (stjConfig?.IgnoreReadOnlyProperties == true && property.IsReadOnly)
					continue;

				// Most-derived-wins: skip if a more-derived type already added this property name.
				if (!seenPropertyNames.Add(property.Name))
					continue;

				var propModel = AnalyzeProperty(property, stjConfig, [], ct);
				if (propModel == null)
					continue;

				// Stamp declaring-type identity for inherited properties.
				if (!isRegisteredType)
				{
					propModel = propModel with
					{
						DeclaringTypeName = currentType.Name,
						DeclaringTypeNamespace = currentType.ContainingNamespace?.ToDisplayString() ?? string.Empty,
						DeclaringTypeFullyQualifiedName = currentType.ToDisplayString()
					};
				}

				builder.Add(propModel);
			}

			currentType = currentType.BaseType;
		}

		return builder.ToImmutable();
	}

	/// <summary>
	/// Internal overload used by nested/object-type analysis: single type only, no base traversal.
	/// </summary>
	private static ImmutableArray<PropertyMappingModel> GetProperties(
		INamedTypeSymbol typeSymbol,
		StjContextConfig? stjConfig,
		HashSet<string> visitedTypes,
		CancellationToken ct
	)
	{
		var builder = ImmutableArray.CreateBuilder<PropertyMappingModel>();

		foreach (var member in typeSymbol.GetMembers())
		{
			ct.ThrowIfCancellationRequested();

			if (member is not IPropertySymbol property)
				continue;

			if (property.DeclaredAccessibility != Accessibility.Public)
				continue;

			if (property.IsStatic || property.IsIndexer)
				continue;

			if (IsConfigureElasticsearchProperty(property))
				continue;

			// IgnoreReadOnlyProperties: skip properties with no setter
			if (stjConfig?.IgnoreReadOnlyProperties == true && property.SetMethod == null && !property.IsReadOnly)
				continue;
			if (stjConfig?.IgnoreReadOnlyProperties == true && property.IsReadOnly)
				continue;

			var propModel = AnalyzeProperty(property, stjConfig, visitedTypes, ct);
			if (propModel != null)
				builder.Add(propModel);
		}

		return builder.ToImmutable();
	}

	private static bool IsConfigureElasticsearchProperty(IPropertySymbol property)
	{
		var containingType = property.ContainingType;
		foreach (var iface in containingType.AllInterfaces)
		{
			if (!iface.ToDisplayString().StartsWith(ConfigureElasticsearchInterfacePrefix, StringComparison.Ordinal))
				continue;

			foreach (var member in iface.GetMembers())
			{
				if (member is not IPropertySymbol)
					continue;

				var impl = containingType.FindImplementationForInterfaceMember(member);
				if (SymbolEqualityComparer.Default.Equals(impl, property))
					return true;
			}
		}
		return false;
	}

	private static PropertyMappingModel? AnalyzeProperty(
		IPropertySymbol property,
		StjContextConfig? stjConfig,
		HashSet<string> visitedTypes,
		CancellationToken ct
	)
	{
		var attrs = property.GetAttributes();

		// Check for [JsonIgnore] — only treat as fully ignored when Condition is Always
		// (the default when Condition is not specified). Conditional ignores like
		// WhenWritingNull/WhenWritingDefault still serialize the field, so the
		// mapping must include them.
		var isIgnored = false;
		var jsonIgnoreAttr = attrs.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == JsonIgnoreAttributeName);
		if (jsonIgnoreAttr != null)
		{
			var conditionArg = jsonIgnoreAttr.NamedArguments.FirstOrDefault(a => a.Key == "Condition");
			if (conditionArg.Key == null)
			{
				// [JsonIgnore] without Condition defaults to Always
				isIgnored = true;
			}
			else if (conditionArg.Value.Value is int condition)
			{
				// JsonIgnoreCondition.Always = 1
				isIgnored = condition == 1;
			}
			else
			{
				isIgnored = true;
			}
		}

		// Check global DefaultIgnoreCondition.Always — but per-property [JsonIgnore]
		// takes precedence (e.g. Condition=Never overrides a global Always)
		if (!isIgnored && jsonIgnoreAttr == null && stjConfig?.IgnoreCondition == DefaultIgnoreCondition.Always)
			isIgnored = true;

		// Get field name from [JsonPropertyName] or apply naming policy
		var fieldName = attrs
			.Where(a => a.AttributeClass?.ToDisplayString() == JsonPropertyNameAttributeName)
			.Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
			.FirstOrDefault() ?? ApplyNamingPolicy(property.Name, stjConfig?.PropertyNamingPolicy ?? NamingPolicy.Unspecified);

		// Determine field type and options from attributes or CLR type
		var (fieldType, options) = DetermineFieldTypeAndOptions(property, attrs, stjConfig);

		// For nested/object types, recursively analyze the element type
		NestedTypeModel? nestedType = null;
		if (fieldType is FieldTypes.Nested or FieldTypes.Object)
			nestedType = AnalyzeNestedType(property.Type, stjConfig, visitedTypes, ct);

		return PropertyMappingModel.Create(property.Name, fieldName, fieldType, isIgnored, options, nestedType);
	}

	private static NestedTypeModel? AnalyzeNestedType(ITypeSymbol typeSymbol, StjContextConfig? stjConfig, HashSet<string> visitedTypes, CancellationToken ct)
	{
		// A dictionary has no fixed sub-fields: its properties (Count, Keys, ...) are not part of the JSON
		if (IsDictionary(typeSymbol))
			return null;

		// Get the element type (unwrap List<T>, T[], etc.)
		var elementType = GetElementType(typeSymbol);
		if (elementType is not INamedTypeSymbol namedType)
			return null;

		// The properties of a framework type (Uri, IPAddress, JsonNode, ...) are not what the serializer writes
		if (IsFrameworkType(namedType))
			return null;

		var fullyQualifiedName = namedType.ToDisplayString();

		// Prevent circular references
		if (!visitedTypes.Add(fullyQualifiedName))
			return null;

		try
		{
			var properties = GetNestedTypeProperties(namedType, stjConfig, visitedTypes, ct);

			if (properties.Length == 0)
				return null;

			return new NestedTypeModel(namedType.Name, fullyQualifiedName, properties);
		}
		finally
		{
			visitedTypes.Remove(fullyQualifiedName);
		}
	}

	private static bool IsFrameworkType(INamedTypeSymbol type)
	{
		var ns = type.ContainingNamespace?.ToDisplayString();
		return ns == "System" || ns?.StartsWith("System.", StringComparison.Ordinal) == true;
	}

	private static bool IsDictionary(ITypeSymbol type)
	{
		if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
			type = nullable.TypeArguments[0];

		static bool IsDictionaryInterface(INamedTypeSymbol i) =>
			i.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>" or "System.Collections.IDictionary";

		return type is INamedTypeSymbol named && (IsDictionaryInterface(named) || named.AllInterfaces.Any(IsDictionaryInterface));
	}

	private static ITypeSymbol GetElementType(ITypeSymbol typeSymbol)
	{
		// Handle nullable
		if (typeSymbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
			typeSymbol = nullable.TypeArguments[0];

		// Handle arrays
		if (typeSymbol is IArrayTypeSymbol arrayType)
			return arrayType.ElementType;

		// Handle generic collections (List<T>, IEnumerable<T>, etc.)
		if (typeSymbol is INamedTypeSymbol namedType && namedType.IsGenericType)
		{
			var originalDef = namedType.OriginalDefinition.ToDisplayString();
			if (originalDef.StartsWith("System.Collections.Generic.", StringComparison.Ordinal) || originalDef == "System.Collections.IEnumerable")
			{
				if (namedType.TypeArguments.Length > 0)
					return namedType.TypeArguments[0];
			}
		}

		return typeSymbol;
	}

	private static ImmutableArray<PropertyMappingModel> GetNestedTypeProperties(
		INamedTypeSymbol typeSymbol,
		StjContextConfig? stjConfig,
		HashSet<string> visitedTypes,
		CancellationToken ct
	)
	{
		var builder = ImmutableArray.CreateBuilder<PropertyMappingModel>();

		foreach (var member in typeSymbol.GetMembers())
		{
			ct.ThrowIfCancellationRequested();

			if (member is not IPropertySymbol property)
				continue;

			if (property.DeclaredAccessibility != Accessibility.Public)
				continue;

			if (property.IsStatic || property.IsIndexer)
				continue;

			var propModel = AnalyzeProperty(property, stjConfig, visitedTypes, ct);
			if (propModel != null)
				builder.Add(propModel);
		}

		return builder.ToImmutable();
	}

	private static (string FieldType, EquatableArray<KeyValuePair<string, string?>> Options) DetermineFieldTypeAndOptions(
		IPropertySymbol property,
		ImmutableArray<AttributeData> attrs,
		StjContextConfig? stjConfig
	)
	{
		var optionsBuilder = new List<KeyValuePair<string, string?>>();

		// Check for explicit type attributes first
		foreach (var attr in attrs)
		{
			var attrName = attr.AttributeClass?.ToDisplayString();

			switch (attrName)
			{
				case TextAttributeName:
					ExtractOptions(attr, optionsBuilder, "Analyzer", "SearchAnalyzer", "Norms", "Index");
					return (FieldTypes.Text, optionsBuilder.ToImmutableArray());

				case KeywordAttributeName:
					ExtractOptions(attr, optionsBuilder, "Normalizer", "IgnoreAbove", "DocValues", "Index");
					return (FieldTypes.Keyword, optionsBuilder.ToImmutableArray());

				case DateAttributeName:
					ExtractOptions(attr, optionsBuilder, "Format", "DocValues", "Index");
					return (FieldTypes.Date, optionsBuilder.ToImmutableArray());

				case LongAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Long, optionsBuilder.ToImmutableArray());

				case IntegerAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Integer, optionsBuilder.ToImmutableArray());

				case ShortAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Short, optionsBuilder.ToImmutableArray());

				case ByteAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Byte, optionsBuilder.ToImmutableArray());

				case FloatAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Float, optionsBuilder.ToImmutableArray());

				case HalfFloatAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.HalfFloat, optionsBuilder.ToImmutableArray());

				case ScaledFloatAttributeName:
					// scaling_factor has no default in Elasticsearch: the attribute's own default (100) is always written
					SetOption(optionsBuilder, "scalingFactor", FormatValue(GetNamedArgRaw(attr, "ScalingFactor") ?? 100d));
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.ScaledFloat, optionsBuilder.ToImmutableArray());

				case UnsignedLongAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.UnsignedLong, optionsBuilder.ToImmutableArray());

				case DateNanosAttributeName:
					ExtractOptions(attr, optionsBuilder, "Format", "DocValues", "Index");
					return (FieldTypes.DateNanos, optionsBuilder.ToImmutableArray());

				case BinaryAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Store");
					return (FieldTypes.Binary, optionsBuilder.ToImmutableArray());

				case DoubleAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Double, optionsBuilder.ToImmutableArray());

				case BooleanAttributeName:
					ExtractOptions(attr, optionsBuilder, "DocValues", "Index");
					return (FieldTypes.Boolean, optionsBuilder.ToImmutableArray());

				case NestedAttributeName:
					ExtractOptions(attr, optionsBuilder, "IncludeInParent", "IncludeInRoot");
					return (FieldTypes.Nested, optionsBuilder.ToImmutableArray());

				case ObjectAttributeName:
					ExtractOptions(attr, optionsBuilder, "Enabled");
					return (FieldTypes.Object, optionsBuilder.ToImmutableArray());

				case IpAttributeName:
					return (FieldTypes.Ip, optionsBuilder.ToImmutableArray());

				case GeoPointAttributeName:
					return (FieldTypes.GeoPoint, optionsBuilder.ToImmutableArray());

				case GeoShapeAttributeName:
					return (FieldTypes.GeoShape, optionsBuilder.ToImmutableArray());

				case CompletionAttributeName:
					ExtractOptions(attr, optionsBuilder, "Analyzer", "SearchAnalyzer");
					return (FieldTypes.Completion, optionsBuilder.ToImmutableArray());

				case DenseVectorAttributeName:
					ExtractOptions(attr, optionsBuilder, "Dims", "Similarity");
					return (FieldTypes.DenseVector, optionsBuilder.ToImmutableArray());

				case FlattenedAttributeName:
					return (FieldTypes.Flattened, optionsBuilder.ToImmutableArray());

				case SemanticTextAttributeName:
					ExtractOptions(attr, optionsBuilder, "InferenceId");
					return (FieldTypes.SemanticText, optionsBuilder.ToImmutableArray());
			}
		}

		// Auto-infer from CLR type
		var fieldType = InferFieldType(property.Type, property, stjConfig);
		return (fieldType, optionsBuilder.ToImmutableArray());
	}

	/// <summary>Sets an option, replacing an earlier value for the same key but keeping its position (insertion order is the emit order).</summary>
	private static void SetOption(List<KeyValuePair<string, string?>> options, string key, string? value)
	{
		var entry = new KeyValuePair<string, string?>(key, value);
		var index = options.FindIndex(o => o.Key == key);
		if (index >= 0)
			options[index] = entry;
		else
			options.Add(entry);
	}

	private static void ExtractOptions(AttributeData attr, List<KeyValuePair<string, string?>> builder, params string[] optionNames)
	{
		foreach (var optionName in optionNames)
		{
			var value = GetNamedArgRaw(attr, optionName);
			if (value != null)
				SetOption(builder, ToCamelCase(optionName), FormatValue(value));
		}
	}

	private static string InferFieldType(ITypeSymbol type, IPropertySymbol? property, StjContextConfig? stjConfig)
	{
		// Unwrap nullable value types (e.g. int?, bool?)
		if (type is INamedTypeSymbol namedType && namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
			type = namedType.TypeArguments[0];

		// System.Text.Json writes byte[] (and Memory<byte>) as one base64 string, not as an array of numbers
		if (IsBinary(type))
			return FieldTypes.Binary;

		// Unwrap array/collection element types — ES doesn't distinguish single values from arrays
		type = UnwrapCollectionElementType(type);

		// Use WithNullableAnnotation to strip nullable reference type annotations (e.g. string? → string)
		var typeName = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();

		return typeName switch
		{
			"string" => FieldTypes.Text,
			"int" or "System.Int32" => FieldTypes.Integer,
			"long" or "System.Int64" => FieldTypes.Long,
			"short" or "System.Int16" => FieldTypes.Short,
			// .NET byte is 0..255 and Elasticsearch byte is -128..127: it is sbyte that fits
			"sbyte" or "System.SByte" => FieldTypes.Byte,
			"byte" or "System.Byte" => FieldTypes.Short,
			// the unsigned types do not fit the signed type of the same width
			"ushort" or "System.UInt16" => FieldTypes.Integer,
			"uint" or "System.UInt32" => FieldTypes.Long,
			"ulong" or "System.UInt64" => FieldTypes.UnsignedLong,
			"double" or "System.Double" => FieldTypes.Double,
			"float" or "System.Single" => FieldTypes.Float,
			"System.Half" => FieldTypes.HalfFloat,
			"decimal" or "System.Decimal" => FieldTypes.Double,
			"bool" or "System.Boolean" => FieldTypes.Boolean,
			"System.DateTime" or "System.DateTimeOffset" or "System.DateOnly" => FieldTypes.Date,
			// written by System.Text.Json as one string
			"System.Guid" or "char" or "System.Char" or "System.TimeSpan" or "System.TimeOnly" or "System.Uri" or "System.Version" => FieldTypes.Keyword,
			"System.Net.IPAddress" => FieldTypes.Ip,
			_ when type.TypeKind == TypeKind.Enum => InferEnumFieldType(type, property, stjConfig),
			_ => FieldTypes.Object
		};
	}

	private static bool IsBinary(ITypeSymbol type)
	{
		if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
			return true;

		return type is INamedTypeSymbol
		{
			IsGenericType: true,
			TypeArguments.Length: 1
		} named && named.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
			named.OriginalDefinition.ToDisplayString() is "System.Memory<T>" or "System.ReadOnlyMemory<T>";
	}

	private static ITypeSymbol UnwrapCollectionElementType(ITypeSymbol type)
	{
		if (type is IArrayTypeSymbol arrayType)
			return arrayType.ElementType;

		if (type is INamedTypeSymbol namedType && namedType.IsGenericType && namedType.TypeArguments.Length == 1)
		{
			var originalDef = namedType.OriginalDefinition.ToDisplayString();
			if (originalDef.StartsWith("System.Collections.Generic.", StringComparison.Ordinal))
				return namedType.TypeArguments[0];
		}

		return type;
	}

	private static string InferEnumFieldType(ITypeSymbol enumType, IPropertySymbol? property, StjContextConfig? stjConfig)
	{
		// Check per-property [JsonConverter(typeof(JsonStringEnumConverter))]
		if (property != null && StjContextAnalyzer.PropertyHasJsonStringEnumConverter(property))
			return FieldTypes.Keyword;

		// Check per-type [JsonConverter(typeof(JsonStringEnumConverter))] or global UseStringEnumConverter
		if (StjContextAnalyzer.IsEnumSerializedAsString(enumType, stjConfig))
			return FieldTypes.Keyword;

		// Default: enum without string converter → keyword (existing behavior, safe default)
		return FieldTypes.Keyword;
	}

	private static object? GetNamedArgRaw(AttributeData attr, string name)
	{
		var arg = attr.NamedArguments.FirstOrDefault(a => a.Key == name);
		return arg.Key != null ? arg.Value.Value : null;
	}

	private static string FormatValue(object value) => value switch
	{
		bool b => b ? "true" : "false",
		string s => $"\"{s}\"",
		IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
		_ => value.ToString() ?? string.Empty
	};

	/// <summary>
	/// Applies a naming policy to a property name to derive the ES field name.
	/// </summary>
	internal static string ApplyNamingPolicy(string name, NamingPolicy policy) => policy switch
	{
		NamingPolicy.CamelCase => ToCamelCase(name),
		NamingPolicy.SnakeCaseLower => ToSnakeCaseLower(name),
		NamingPolicy.SnakeCaseUpper => ToSnakeCaseUpper(name),
		NamingPolicy.KebabCaseLower => ToKebabCaseLower(name),
		NamingPolicy.KebabCaseUpper => ToKebabCaseUpper(name),
		_ => ToCamelCase(name) // Default/Unspecified → camelCase (preserve existing behavior)
	};

	internal static string ToCamelCase(string name)
	{
		if (string.IsNullOrEmpty(name))
			return name;

		if (name.Length == 1)
			return name.ToLowerInvariant();

		return char.ToLowerInvariant(name[0]) + name.Substring(1);
	}

	internal static string ToSnakeCaseLower(string name)
	{
		if (string.IsNullOrEmpty(name))
			return name;

		var sb = new StringBuilder();
		for (var i = 0; i < name.Length; i++)
		{
			var c = name[i];
			if (char.IsUpper(c))
			{
				if (i > 0)
					sb.Append('_');
				sb.Append(char.ToLowerInvariant(c));
			}
			else
			{
				sb.Append(c);
			}
		}

		return sb.ToString();
	}

	internal static string ToSnakeCaseUpper(string name) => ToSnakeCaseLower(name).ToUpperInvariant();

	internal static string ToKebabCaseLower(string name)
	{
		if (string.IsNullOrEmpty(name))
			return name;

		var sb = new StringBuilder();
		for (var i = 0; i < name.Length; i++)
		{
			var c = name[i];
			if (char.IsUpper(c))
			{
				if (i > 0)
					sb.Append('-');
				sb.Append(char.ToLowerInvariant(c));
			}
			else
			{
				sb.Append(c);
			}
		}

		return sb.ToString();
	}

	internal static string ToKebabCaseUpper(string name) => ToKebabCaseLower(name).ToUpperInvariant();

	private const string ConfigureElasticsearchInterfacePrefix = "Elastic.Mapping.IConfigureElasticsearch<";

	private static (bool HasConfigureAnalysis, bool HasConfigureMappings, string? MappingsBuilderTypeName) DetectConfigureMethods(INamedTypeSymbol typeSymbol)
	{
		// Check if the type implements IConfigureElasticsearch<T>
		var implementsInterface = typeSymbol.AllInterfaces.Any(
			i => i.ToDisplayString().StartsWith(ConfigureElasticsearchInterfacePrefix, StringComparison.Ordinal)
		);

		// Check for static methods (legacy) or instance methods (interface)
		var hasConfigureAnalysis = implementsInterface || typeSymbol
			.GetMembers("ConfigureAnalysis")
			.OfType<IMethodSymbol>()
			.Any(m => m.IsStatic && m.Parameters.Length == 1);

		var configureMappingsMethod = typeSymbol.GetMembers("ConfigureMappings").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1);

		var hasConfigureMappings = implementsInterface || configureMappingsMethod != null;
		string? mappingsBuilderTypeName = null;

		if (configureMappingsMethod != null)
		{
			var parameterType = configureMappingsMethod.Parameters[0].Type;
			mappingsBuilderTypeName = parameterType.Name;
		}

		return (hasConfigureAnalysis, hasConfigureMappings, mappingsBuilderTypeName);
	}
}
