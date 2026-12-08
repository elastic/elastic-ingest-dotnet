// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Mapping.Mappings.Definitions;

namespace Elastic.Mapping.Mappings;

/// <summary>
/// Immutable mapping overrides configuration.
/// Contains field overrides, runtime fields, and dynamic templates.
/// </summary>
public sealed class MappingOverrides
{
	/// <summary>The configured field overrides by field path.</summary>
	public IReadOnlyDictionary<string, IFieldDefinition> Fields { get; }

	/// <summary>The configured runtime fields.</summary>
	public IReadOnlyDictionary<string, RuntimeFieldDefinition> RuntimeFields { get; }

	/// <summary>The configured dynamic templates.</summary>
	public IReadOnlyList<DynamicTemplateDefinition> DynamicTemplates { get; }

	/// <summary>The container intent per field path (internal; not part of the public contract).</summary>
	internal IReadOnlyDictionary<string, FieldContainer> FieldContainers { get; }

	/// <summary>
	/// Full mapping JSON documents merged in via <see cref="Mappings.MappingsBuilder{TDocument}.Merge{TOther}(IStaticMappingResolver{TOther})"/>.
	/// Applied after <see cref="Fields"/> so that paths already present on this builder are never overwritten.
	/// </summary>
	internal IReadOnlyList<string> MergeSources { get; }

	internal MappingOverrides(
		IReadOnlyDictionary<string, IFieldDefinition> fields,
		IReadOnlyDictionary<string, RuntimeFieldDefinition> runtimeFields,
		IReadOnlyList<DynamicTemplateDefinition> dynamicTemplates,
		IReadOnlyDictionary<string, FieldContainer>? fieldContainers = null,
		IReadOnlyList<string>? mergeSources = null
	)
	{
		Fields = fields;
		RuntimeFields = runtimeFields;
		DynamicTemplates = dynamicTemplates;
		FieldContainers = fieldContainers ?? new Dictionary<string, FieldContainer>();
		MergeSources = mergeSources ?? [];
	}

	/// <summary>Returns true if any mapping overrides are configured.</summary>
	public bool HasConfiguration => Fields.Count > 0 || RuntimeFields.Count > 0 || DynamicTemplates.Count > 0 || MergeSources.Count > 0;

	/// <summary>
	/// Merges these mapping overrides into an existing mappings JSON string.
	/// <para>
	/// A field override of the same type as the existing field adds to it: the base's keys stay unless the override sets
	/// them, and a child declared in <c>properties</c> or <c>fields</c> wins over a base child of the same name. An override
	/// of another type replaces the definition: keys of the base that the override does not set are dropped, and only the
	/// <c>properties</c> (object or nested fields) or <c>fields</c> (multi-fields of a leaf) the new type can have are kept. Merge sources (<c>Merge</c>) only add: fields, runtime fields and dynamic templates the mapping
	/// does not have; <c>dynamic</c>, <c>_source</c> and <c>_meta</c> of a source are not copied.
	/// </para>
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// Thrown when a field's <see cref="FieldContainer"/> intent contradicts the known parent type,
	/// e.g. <see cref="FieldContainer.Field"/> on an object/nested parent, or
	/// <see cref="FieldContainer.Property"/> on a leaf parent.
	/// </exception>
	public string MergeIntoMappings(string mappingsJson)
	{
		if (!HasConfiguration)
			return mappingsJson;

		var node = JsonNode.Parse(mappingsJson)?.AsObject() ?? [];

		// Merge field overrides into properties
		if (Fields.Count > 0)
		{
			var properties = node["properties"]?.AsObject();
			if (properties == null)
			{
				properties = [];
				node["properties"] = properties;
			}

			// Sort by depth ascending so parent fields are always merged before their children,
			// making explicit-intent merges order-independent regardless of declaration order.
			foreach (var kvp in Fields.OrderBy(f => f.Key.Count(c => c == '.')))
			{
				var container = FieldContainers.TryGetValue(kvp.Key, out var c) ? c : FieldContainer.Auto;
				MergeFieldAtPath(properties, kvp.Key, kvp.Value, container);
			}
		}

		// Merge runtime fields
		if (RuntimeFields.Count > 0)
		{
			var runtime = node["runtime"]?.AsObject();
			if (runtime == null)
			{
				runtime = [];
				node["runtime"] = runtime;
			}

			foreach (var kvp in RuntimeFields)
				runtime[kvp.Key] = kvp.Value.ToJson();
		}

		// Merge dynamic templates
		if (DynamicTemplates.Count > 0)
		{
			var templates = node["dynamic_templates"]?.AsArray();
			if (templates == null)
			{
				templates = [];
				node["dynamic_templates"] = templates;
			}

			foreach (var template in DynamicTemplates)
				templates.Add((JsonNode)template.ToJson());
		}

		// Merge sources (from Merge<TOther>()) are applied last, additively: any path/key
		// already present on this mapping (base shape or an explicit override above) wins.
		foreach (var source in MergeSources)
		{
			var sourceNode = JsonNode.Parse(source)?.AsObject();
			if (sourceNode == null)
				continue;

			if (sourceNode["properties"]?.AsObject() is { } sourceProperties)
			{
				var properties = node["properties"]?.AsObject();
				if (properties == null)
				{
					properties = [];
					node["properties"] = properties;
				}
				MergeFieldsContainer(properties, sourceProperties);
			}

			if (sourceNode["runtime"]?.AsObject() is { } sourceRuntime)
			{
				var runtime = node["runtime"]?.AsObject();
				if (runtime == null)
				{
					runtime = [];
					node["runtime"] = runtime;
				}
				MergeFieldsContainer(runtime, sourceRuntime);
			}

			// A dynamic template of the source decides how fields it does not declare are mapped, so its fields
			// can depend on it: add the ones whose name the target does not have, the target's own win.
			// `dynamic`, `_source` and `_meta` describe the document type that owns the mapping, not the fields,
			// and are deliberately not copied from a source.
			if (sourceNode["dynamic_templates"]?.AsArray() is { } sourceTemplates)
			{
				var templates = node["dynamic_templates"]?.AsArray();
				if (templates == null)
				{
					templates = [];
					node["dynamic_templates"] = templates;
				}

				var names = new HashSet<string>(templates.OfType<JsonObject>().SelectMany(t => t.Select(e => e.Key)));
				foreach (var template in sourceTemplates.OfType<JsonObject>())
				{
					if (template.Select(e => e.Key).All(names.Add))
						templates.Add(template.DeepClone());
				}
			}
		}

		return node.ToJsonString(new JsonSerializerOptions
		{
			WriteIndented = false
		});
	}

	/// <summary>
	/// Additively folds a source field-name-to-definition map (e.g. a <c>properties</c> or <c>fields</c>
	/// container) into the target's: field names absent on the target are deep-cloned in wholesale.
	/// A field name already present on the target is never reconciled at the definition level — its
	/// own keys (<c>type</c>, <c>analyzer</c>, etc.) are left completely untouched, target always wins —
	/// only its nested <c>properties</c>/<c>fields</c> sub-containers are recursed into, so a missing
	/// child of an existing object/nested field can still be added.
	/// </summary>
	private static void MergeFieldsContainer(JsonObject target, JsonObject source)
	{
		foreach (var kvp in source)
		{
			if (!target.TryGetPropertyValue(kvp.Key, out var existingValue) || existingValue is not JsonObject existingDef)
			{
				target[kvp.Key] = kvp.Value?.DeepClone();
				continue;
			}

			if (kvp.Value is not JsonObject sourceDef)
				continue;

			// the target decides what the field is: sub-properties only go into an object or nested field, multi-fields only
			// into a leaf, so a source that maps the same name as another kind of field adds nothing invalid
			var targetType = existingDef["type"]?.GetValue<string>();
			if (targetType == null || ObjectTypes.Contains(targetType))
				MergeNestedContainer(existingDef, sourceDef, "properties");
			if (targetType != null && !ObjectTypes.Contains(targetType))
				MergeNestedContainer(existingDef, sourceDef, "fields");
		}
	}

	private static void MergeNestedContainer(JsonObject targetDef, JsonObject sourceDef, string containerKey)
	{
		if (sourceDef[containerKey]?.AsObject() is not { } sourceContainer)
			return;

		var targetContainer = targetDef[containerKey]?.AsObject();
		if (targetContainer == null)
		{
			targetDef[containerKey] = sourceContainer.DeepClone();
			return;
		}

		MergeFieldsContainer(targetContainer, sourceContainer);
	}

	private static readonly HashSet<string> ObjectTypes =
	[
		"object",
		"nested"
	];

	private static void MergeFieldAtPath(JsonObject properties, string path, IFieldDefinition definition, FieldContainer intent)
	{
		var parts = path.Split('.');
		var current = properties;

		for (var i = 0; i < parts.Length - 1; i++)
		{
			var part = parts[i];
			var next = current[part]?.AsObject();
			var isTerminalParent = i == parts.Length - 2;

			if (next == null)
			{
				if (isTerminalParent && intent == FieldContainer.Field)
				{
					// Cannot attach a multi-field to a non-existent parent.
					// Silently creating type:object would be wrong and reproduce the bug.
					throw new InvalidOperationException(
						$"Cannot add '{parts[parts.Length - 1]}' as a multi-field of '{string.Join(".", parts, 0, parts.Length - 1)}': " +
							$"the parent field is not defined. " +
							$"Define the parent field first, or use AddProperty(\"{path}\", ...) if you intended a sub-property."
					);
				}

				// Property intent or intermediate segment: create an object parent.
				next = new JsonObject
				{
					["type"] = "object"
				};
				current[part] = next;
			}

			var parentType = next["type"]?.GetValue<string>();
			var isObjectLike = parentType == null || ObjectTypes.Contains(parentType);

			if (isTerminalParent)
			{
				string containerKey;
				switch (intent)
				{
					case FieldContainer.Field:
						if (!isObjectLike)
						{
							// Leaf parent — correct for Field intent. Container = fields.
							containerKey = "fields";
						}
						else if (parentType != null)
						{
							// Known object/nested — contradiction.
							throw new InvalidOperationException(
								$"Cannot add '{parts[parts.Length - 1]}' as a multi-field of '{string.Join(".", parts, 0, parts.Length - 1)}' " +
									$"(type: {parentType}): object and nested fields use sub-properties. " + $"Use AddProperty(\"{path}\", ...) instead."
							);
						}
						else
						{
							// Parent exists but type is null/unknown — fall back to properties to avoid corruption.
							containerKey = "properties";
						}
						break;

					case FieldContainer.Property:
						if (isObjectLike)
						{
							// Object/nested parent — correct for Property intent. Container = properties.
							containerKey = "properties";
						}
						else
						{
							// Known leaf type — contradiction.
							throw new InvalidOperationException(
								$"Cannot add '{parts[parts.Length - 1]}' as a sub-property of '{string.Join(".", parts, 0, parts.Length - 1)}' " +
									$"(type: {parentType}): leaf fields use multi-fields. " + $"Use AddField(\"{path}\", ...) instead."
							);
						}
						break;

					default: // Auto — preserve today's inference
						containerKey = isObjectLike ? "properties" : "fields";
						break;
				}

				var container = next[containerKey]?.AsObject();
				if (container == null)
				{
					container = [];
					next[containerKey] = container;
				}
				current = container;
			}
			else
			{
				// Intermediate segment: use Auto inference unconditionally.
				var isLeafType = parentType != null && !ObjectTypes.Contains(parentType);
				var containerKey = isLeafType ? "fields" : "properties";
				var container = next[containerKey]?.AsObject();
				if (container == null)
				{
					container = [];
					next[containerKey] = container;
				}
				current = container;
			}
		}

		var fieldName = parts[parts.Length - 1];
		var existing = current[fieldName]?.AsObject();
		var newDef = definition.ToJson();

		if (existing == null)
		{
			current[fieldName] = newDef;
			return;
		}

		// Same type: the override adds to the field. The base's own keys (the analyzer of a text field that is only given a
		// multi-field, say) stay unless the override sets them, and a child the override declares in `properties` or
		// `fields` wins over the base child of the same name.
		// Another type: the override replaces the definition. Keys of the base that the new definition does not set
		// (analyzer, norms, ...) are dropped, since they may be invalid for the new type; only the nested containers the new
		// type can have, `properties` for an object or nested field and `fields` (multi-fields) for a leaf, are carried over.
		var newType = newDef["type"]?.GetValue<string>();
		if (newType == null || newType == existing["type"]?.GetValue<string>())
		{
			foreach (var kvp in newDef)
			{
				if (kvp.Key is "properties" or "fields" && kvp.Value is JsonObject declared && existing[kvp.Key] is JsonObject kept)
				{
					foreach (var child in declared)
						kept[child.Key] = child.Value?.DeepClone();
				}
				else
					existing[kvp.Key] = kvp.Value?.DeepClone();
			}
			return;
		}

		var newIsObjectLike = newType == null || ObjectTypes.Contains(newType);
		foreach (var containerKey in new[]
		{
			"properties",
			"fields"
		})
		{
			if (containerKey == "properties" ? !newIsObjectLike : newIsObjectLike && newType != null)
				continue;
			if (existing[containerKey] is not JsonObject carried)
				continue;
			if (newDef[containerKey] is JsonObject declared)
			{
				foreach (var child in declared)
					carried[child.Key] = child.Value?.DeepClone();
			}
			newDef[containerKey] = carried.DeepClone();
		}

		current[fieldName] = newDef;
	}

	/// <summary>
	/// Creates an empty MappingOverrides instance.
	/// </summary>
	public static MappingOverrides Empty { get; } = new(new Dictionary<string, IFieldDefinition>(), new Dictionary<string, RuntimeFieldDefinition>(), []);
}
