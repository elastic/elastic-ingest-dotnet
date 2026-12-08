// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Elastic.Mapping;

/// <summary>
/// Resolves TypeFieldMetadata and field names for types via context or attribute-based discovery.
/// Thread-safe with built-in caching.
/// </summary>
/// <remarks>
/// Types registered in the <see cref="IElasticsearchMappingContext"/> resolve from the generated metadata without reflection.
/// Any other type falls back to reflection over its public properties, which the trimmer cannot see:
/// the members that can reach that fallback carry <c>RequiresUnreferencedCode</c>, so a Native AOT or trimmed application
/// is warned where it uses them. Register the type in a context to stay clear of it.
/// </remarks>
public class TypeFieldMetadataResolver(IElasticsearchMappingContext? context = null)
{
	private const string ReflectionFallback =
		"Types that are not in the mapping context are discovered with reflection over their public properties. Register the type in an [ElasticsearchMappingContext] to avoid it.";

	private readonly ConcurrentDictionary<Type, TypeFieldMetadata?> _typeCache = new();
	private readonly ConcurrentDictionary<MemberInfo, string> _fieldNameCache = new();

	/// <summary>Resolves the ES field name for a C# member.</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public string Resolve(MemberInfo member) => _fieldNameCache.GetOrAdd(member, ResolveFieldName);

	/// <summary>Checks if a property should be ignored.</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public bool IsIgnored(MemberInfo member)
	{
		var metadata = GetTypeMetadata(member.DeclaringType);
		if (metadata != null)
			return metadata.IgnoredProperties.Contains(member.Name);

		return member.GetCustomAttribute<JsonIgnoreAttribute>() != null;
	}

	/// <summary>Gets the generated property map for materialization.</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public Dictionary<string, PropertyInfo>? GetGeneratedPropertyMap(Type type) => GetTypeMetadata(type)?.GetPropertyMapFunc?.Invoke();

	/// <summary>Checks if a member's field is a text type (requires .keyword for exact-match operations).</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public bool IsTextField(MemberInfo member)
	{
		var metadata = GetTypeMetadata(member.DeclaringType);
		if (metadata?.TextFields != null)
			return metadata.TextFields.Contains(member.Name);

		// Reflection fallback: string type without [Keyword] attribute
		var memberType = member switch
		{
			PropertyInfo prop => prop.PropertyType,
			FieldInfo field => field.FieldType,
			_ => null
		};

		if (memberType == null)
			return false;

		var underlying = Nullable.GetUnderlyingType(memberType) ?? memberType;
		return underlying == typeof(string) && member.GetCustomAttribute<KeywordAttribute>() == null;
	}

	/// <summary>Gets which resolution path was used for a type.</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public MetadataSource? GetResolutionSource(Type type) => GetTypeMetadata(type)?.Source;

	/// <summary>Gets resolved metadata for a type.</summary>
#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	public TypeFieldMetadata? GetTypeMetadata(Type? type)
	{
		if (type == null)
			return null;

		return _typeCache.GetOrAdd(type, ResolveMetadata);
	}

#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	private TypeFieldMetadata? ResolveMetadata(Type type)
	{
		// 1. Context-based (pre-computed by source generator)
		if (context?.All.TryGetValue(type, out var fromContext) == true)
			return fromContext;

		// 2. Attribute-based discovery
		return DiscoverFromAttributes(type);
	}

#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	private string ResolveFieldName(MemberInfo member)
	{
		var metadata = GetTypeMetadata(member.DeclaringType);
		if (metadata?.PropertyToField.TryGetValue(member.Name, out var fieldName) == true)
			return fieldName;

		// Fallback for unmapped types
		var jsonAttr = member.GetCustomAttribute<JsonPropertyNameAttribute>();
		return jsonAttr?.Name ?? ToCamelCase(member.Name);
	}

#if NET8_0_OR_GREATER
	[RequiresUnreferencedCode(ReflectionFallback)]
#endif
	private static TypeFieldMetadata? DiscoverFromAttributes(Type type)
	{
		var map = new Dictionary<string, string>();
		var ignored = new HashSet<string>();
		var textFields = new HashSet<string>();

		foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
		{
			if (prop.GetCustomAttribute<JsonIgnoreAttribute>() != null)
			{
				_ = ignored.Add(prop.Name);
				continue;
			}

			var jsonName = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
			map[prop.Name] = jsonName?.Name ?? ToCamelCase(prop.Name);

			// String without [Keyword] → text field
			var propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
			if (propType == typeof(string) && prop.GetCustomAttribute<KeywordAttribute>() == null)
				_ = textFields.Add(prop.Name);
		}

		if (map.Count == 0)
			return null;

		return new TypeFieldMetadata(map, ignored, null)
		{
			Source = MetadataSource.Attributes,
			TextFields = textFields
		};
	}

	/// <summary>The rules of <c>JsonNamingPolicy.CamelCase</c>, so the name matches what the serializer writes (<c>HTTPStatus</c> is <c>httpStatus</c>).</summary>
	internal static string ToCamelCase(string name)
	{
		if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
			return name;

		var chars = name.ToCharArray();
		for (var i = 0; i < chars.Length; i++)
		{
			if (i == 1 && !char.IsUpper(chars[i]))
				break;

			var hasNext = i + 1 < chars.Length;
			if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
			{
				if (chars[i + 1] == ' ')
					chars[i] = char.ToLowerInvariant(chars[i]);

				break;
			}

			chars[i] = char.ToLowerInvariant(chars[i]);
		}

		return new string(chars);
	}
}
