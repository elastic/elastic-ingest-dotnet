// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;
using Elastic.Mapping.Generator.Emitters;

namespace Elastic.Mapping.Generator.Model;

/// <summary>
/// What one context has to emit of the code that contexts share. Extension classes, base-type extension classes and nested
/// builders exist once per compilation: the first context in name order claims each of them. The plan holds only the verdicts,
/// so editing a context changes the plan of another context only when a claim moves.
/// </summary>
internal sealed record ContextPlan(
	/// <summary>Prefix the hint names with the namespace: another context has the same simple name.</summary>
	bool QualifyHints,
	/// <summary>Parallel to <see cref="ContextMappingModel.TypeRegistrations"/>.</summary>
	EquatableArray<RegistrationPlan> Registrations,
	/// <summary>The merged shape of every nested type this context emits a builder for.</summary>
	EquatableArray<NestedTypeModel> NestedTypes
);

internal sealed record RegistrationPlan(
	/// <summary>This context emits the <c>{Type}MappingsExtensions</c> class of the registration.</summary>
	bool EmitExtensions,
	/// <summary>Nested builder classes the extension class file declares.</summary>
	EquatableArray<string> ExtensionNestedBuilders,
	/// <summary>Base-type extension classes this context emits.</summary>
	EquatableArray<BaseExtensionPlan> BaseExtensions
);

internal sealed record BaseExtensionPlan(string DeclaringTypeFullyQualifiedName, bool QualifyHint, EquatableArray<string> NestedBuilders);

/// <summary>The plans of all contexts, in name order. Entries are looked up by namespace and name.</summary>
internal sealed record ContextPlanEntry(string Namespace, string ContextTypeName, ContextPlan Plan);

/// <summary>An analysis anchor with the components of every registration that shares it, emitted once per anchor.</summary>
internal sealed record AnchorEmission(AnalysisAnchorModel Anchor, AnalysisComponentsModel Components);

internal static class EmissionPlanner
{
	public static EquatableArray<ContextPlanEntry> Plan(ImmutableArray<ContextMappingModel> collected)
	{
		var models = Order(collected);

		var emittedExtensionKeys = new HashSet<string>();
		var emittedBaseExtensionKeys = new HashSet<string>();
		var emittedNestedBuilders = new HashSet<string>();
		var merged = MergeNestedTypes(models);

		var simpleNames = models.GroupBy(m => m.ContextTypeName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
		var baseNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
		var entries = ImmutableArray.CreateBuilder<ContextPlanEntry>(models.Length);

		foreach (var model in models)
		{
			var registrations = ImmutableArray.CreateBuilder<RegistrationPlan>(model.TypeRegistrations.Length);
			var nestedNames = new List<string>();
			foreach (var reg in model.TypeRegistrations)
			{
				var emitExtensions = emittedExtensionKeys.Add($"{model.Namespace}.{reg.TypeFullyQualifiedName}");
				var extensionNested = emitExtensions
					? MappingsBuilderEmitter.OwnNestedTypeNames(reg.TypeModel).Where(emittedNestedBuilders.Add).ToImmutableArray()
					: ImmutableArray<string>.Empty;
				nestedNames.AddRange(extensionNested);

				var baseExtensions = ImmutableArray.CreateBuilder<BaseExtensionPlan>();
				foreach (var group in BaseGroups(reg))
				{
					var declaringNs = group.First().DeclaringTypeNamespace ?? string.Empty;
					if (!emittedBaseExtensionKeys.Add($"{declaringNs}::{group.Key}"))
						continue;

					var declaringName = group.First().DeclaringTypeName!;
					baseNameCounts[declaringName] = baseNameCounts.TryGetValue(declaringName, out var count) ? count + 1 : 1;
					var groupNested = MappingsBuilderEmitter.BaseNestedTypeNames(group).Where(emittedNestedBuilders.Add).ToImmutableArray();
					nestedNames.AddRange(groupNested);
					baseExtensions.Add(new BaseExtensionPlan(group.Key, QualifyHint: false, groupNested));
				}

				registrations.Add(new RegistrationPlan(emitExtensions, extensionNested, baseExtensions.ToImmutable()));
			}

			entries.Add(
				new ContextPlanEntry(
					model.Namespace,
					model.ContextTypeName,
					new ContextPlan(simpleNames[model.ContextTypeName] > 1, registrations.ToImmutable(), nestedNames.Select(n => merged[n]).ToImmutableArray())
				)
			);
		}

		// A base type name that two namespaces share would give two files the same hint name.
		var result = entries.ToImmutable();
		if (baseNameCounts.Values.All(c => c == 1))
			return result;

		var qualified = ImmutableArray.CreateBuilder<ContextPlanEntry>(result.Length);
		for (var i = 0; i < result.Length; i++)
		{
			var entry = result[i];
			var registrations = entry
				.Plan
				.Registrations
				.Select((r, regIndex) =>
				{
					var reg = models[i].TypeRegistrations[regIndex];
					var names = BaseGroups(reg).ToDictionary(g => g.Key, g => g.First().DeclaringTypeName!, StringComparer.Ordinal);
					return r with
					{
						BaseExtensions = r
							.BaseExtensions
							.Select(
								b =>
									b with
									{
										QualifyHint = baseNameCounts[names[b.DeclaringTypeFullyQualifiedName]] > 1
									}
							)
							.ToImmutableArray()
					};
				})
				.ToImmutableArray();
			qualified.Add(entry with
			{
				Plan = entry.Plan with
				{
					Registrations = registrations
				}
			});
		}
		return qualified.ToImmutable();
	}

	/// <summary>Analysis components merged per anchor over all registrations: one registration may delegate to a factory that adds synonym analyzers another one lacks.</summary>
	public static EquatableArray<AnchorEmission> Anchors(ImmutableArray<ContextMappingModel> collected)
	{
		var anchors = new Dictionary<string, (AnalysisAnchorModel Anchor, AnalysisComponentsModel Components)>();
		foreach (var model in Order(collected))
		{
			foreach (var reg in model.TypeRegistrations)
			{
				if (reg.AnalysisAnchor == null || !reg.AnalysisComponents.HasAnyComponents)
					continue;

				var key = $"{reg.AnalysisAnchor.Namespace}::{reg.AnalysisAnchor.FullyQualifiedName}";
				anchors[key] = anchors.TryGetValue(key, out var existing)
					? (existing.Anchor, existing.Components.Merge(reg.AnalysisComponents))
					: (reg.AnalysisAnchor, reg.AnalysisComponents);
			}
		}

		return anchors.Values.Select(a => new AnchorEmission(a.Anchor, a.Components)).ToImmutableArray();
	}

	/// <summary>Syntax-tree order is not stable, and the first context to claim shared code wins: order by name.</summary>
	public static ImmutableArray<ContextMappingModel> Order(ImmutableArray<ContextMappingModel> collected) =>
		collected.OrderBy(m => m.Namespace, StringComparer.Ordinal).ThenBy(m => m.ContextTypeName, StringComparer.Ordinal).ToImmutableArray();

	/// <summary>
	/// A nested type can be analyzed differently by different contexts (a per-context <c>DefaultIgnoreCondition</c>).
	/// Every observation of a nested type name merges into one shape, so whichever context emits the builder emits all members.
	/// </summary>
	private static Dictionary<string, NestedTypeModel> MergeNestedTypes(ImmutableArray<ContextMappingModel> models)
	{
		var merged = new Dictionary<string, NestedTypeModel>();
		foreach (var model in models)
			foreach (var reg in model.TypeRegistrations)
				foreach (var prop in reg.TypeModel.Properties)
				{
					if (prop.IsIgnored || prop.NestedType == null)
						continue;

					merged[prop.NestedType.TypeName] = merged.TryGetValue(prop.NestedType.TypeName, out var existing)
						? existing.MergeWith(prop.NestedType)
						: prop.NestedType;
				}
		return merged;
	}

	/// <summary>Properties inherited from a base type, grouped by the declaring type: each base type's extension class is emitted once.</summary>
	public static IEnumerable<IGrouping<string, PropertyMappingModel>> BaseGroups(TypeRegistration reg) =>
		reg.TypeModel.Properties.Where(p => p.DeclaringTypeName != null && !p.IsIgnored).GroupBy(p => p.DeclaringTypeFullyQualifiedName!);
}
