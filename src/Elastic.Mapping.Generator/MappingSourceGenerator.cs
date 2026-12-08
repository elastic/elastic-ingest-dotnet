// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Immutable;
using System.Globalization;
using Elastic.Mapping.Generator.Analysis;
using Elastic.Mapping.Generator.Diagnostics;
using Elastic.Mapping.Generator.Emitters;
using Elastic.Mapping.Generator.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elastic.Mapping.Generator;

/// <summary>
/// Incremental source generator that generates Elasticsearch mapping resolver classes
/// from context classes annotated with <c>[ElasticsearchMappingContext]</c>.
/// </summary>
[Generator]
public class MappingSourceGenerator : IIncrementalGenerator
{
	private const string ElasticsearchMappingContextAttributeName = "Elastic.Mapping.ElasticsearchMappingContextAttribute";
	private const string IndexAttributePrefix = "Elastic.Mapping.IndexAttribute<";
	private const string DataStreamAttributePrefix = "Elastic.Mapping.DataStreamAttribute<";
	private const string WiredStreamAttributePrefix = "Elastic.Mapping.WiredStreamAttribute<";
	private const string ConfigureElasticsearchInterfacePrefix = "Elastic.Mapping.IConfigureElasticsearch<";
	private const string AiEnrichmentAttributePrefix = "Elastic.Mapping.AiEnrichmentAttribute<";

	// Ingest property attribute names
	private const string IdAttributeName = "Elastic.Mapping.IdAttribute";
	private const string ContentHashAttributeName = "Elastic.Mapping.ContentHashAttribute";
	private const string TimestampAttributeName = "Elastic.Mapping.TimestampAttribute";
	private const string BatchIndexDateAttributeName = "Elastic.Mapping.BatchIndexDateAttribute";
	private const string LastUpdatedAttributeName = "Elastic.Mapping.LastUpdatedAttribute";

	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		// ForAttributeWithMetadataName finds the attributed declarations without running the transform on every
		// syntax node, and resolves the attribute symbol instead of matching its name as text.
		var contextModels = context
			.SyntaxProvider
			.ForAttributeWithMetadataName(
				ElasticsearchMappingContextAttributeName,
				predicate: static (node, _) => IsCandidateContextClass(node),
				transform: static (ctx, ct) => GetContextModel(ctx, ct)
			)
			.Where(static model => model != null)
			.Select(static (model, _) => model!)
			.WithTrackingName(TrackingNames.ContextModel);

		// The emission pipeline sees models without source offsets, so editing a file above a context
		// leaves the models equal and every later step cached.
		var emissionModels = contextModels.Select(static (model, _) => model.WithoutSourceLocations()).WithTrackingName(TrackingNames.EmissionModel);

		// Extension classes, base-type extension classes and nested builders are shared by contexts: the first context in
		// name order emits each. Collect needs every model, so it only decides who emits what (the plan); the emission
		// itself is one step per context and runs again only when that context's model or its plan changed.
		var allModels = emissionModels.Collect().WithTrackingName(TrackingNames.AllModels);
		var plans = allModels.Select(static (models, _) => EmissionPlanner.Plan(models)).WithTrackingName(TrackingNames.Plans);
		var contextEmissions = emissionModels
			.Combine(plans)
			.Select(static (pair, _) => new ContextEmission(pair.Left, PlanFor(pair.Right, pair.Left)))
			.WithTrackingName(TrackingNames.ContextEmission);

		// The generated code uses raw string literals and file-scoped namespaces: with an older language version it
		// would only add compile errors in files nobody wrote, so the context is reported instead of generated.
		var oldLanguageVersion = context
			.ParseOptionsProvider
			.Select(
				static (options, _) => options is CSharpParseOptions csharp
					? LanguageVersionFacts.MapSpecifiedToEffectiveVersion(csharp.LanguageVersion)
					: LanguageVersion.Latest
			)
			.Select(static (version, _) => version < LanguageVersion.CSharp11 ? version.ToDisplayString() : null)
			.WithTrackingName(TrackingNames.OldLanguageVersion);
		context.RegisterSourceOutput(contextEmissions.Combine(oldLanguageVersion), static (ctx, pair) =>
		{
			if (pair.Right == null)
				EmitContext(ctx, pair.Left);
		});
		context.RegisterSourceOutput(contextModels.Combine(oldLanguageVersion), static (ctx, pair) =>
		{
			if (pair.Right != null)
				ctx.ReportDiagnostic(
					Diagnostic.Create(
						MappingDiagnostics.LanguageVersionTooLow,
						pair.Left.ContextLocation?.ToLocation() ?? Location.None,
						pair.Left.ContextTypeName,
						pair.Right
					)
				);
		});

		var anchors = allModels.Select(static (models, _) => EmissionPlanner.Anchors(models)).WithTrackingName(TrackingNames.Anchors);
		context.RegisterSourceOutput(anchors, static (ctx, emissions) => EmitAnchors(ctx, emissions));

		// Diagnostics with a source location depend on offsets, so they have their own pipeline.
		var findings = contextModels.Select(static (model, _) => model.AllMisuseFindings).WithTrackingName(TrackingNames.MisuseFindings);
		context.RegisterSourceOutput(findings, static (ctx, misuse) => ReportMisuse(ctx, misuse));

		var problems = contextModels.Select(static (model, _) => model.Problems).WithTrackingName(TrackingNames.Problems);
		context.RegisterSourceOutput(problems, static (ctx, found) => ReportProblems(ctx, found));

		var aiEnrichments = contextModels
			.Where(static model => model.AiEnrichment != null)
			.Select(
				static (model, _) => new AiEnrichmentUse(
					model.Namespace,
					model.ContextTypeName,
					model.AiEnrichment!.DocumentTypeName,
					model.AiEnrichment.DocumentTypeFullyQualifiedName,
					model.AiEnrichmentLocation
				)
			)
			.Collect()
			.WithTrackingName(TrackingNames.AiEnrichments);
		context.RegisterSourceOutput(aiEnrichments, static (ctx, uses) => ReportDuplicateAiEnrichment(ctx, uses));
	}

	private static ContextPlan PlanFor(EquatableArray<ContextPlanEntry> plans, ContextMappingModel model)
	{
		// A context that is in the model set is in the plan: both come from the same Collect.
		var matches = plans.Where(p => p.Namespace == model.Namespace && p.ContextTypeName == model.ContextTypeName).ToList();
		return matches[0].Plan;
	}

	/// <summary>A context with the verdicts on what it emits of the shared code.</summary>
	private sealed record ContextEmission(ContextMappingModel Model, ContextPlan Plan);

	/// <summary>Where a context applies <c>[AiEnrichment&lt;T&gt;]</c>.</summary>
	private sealed record AiEnrichmentUse(
		string Namespace,
		string ContextTypeName,
		string DocumentTypeName,
		string DocumentTypeFullyQualifiedName,
		SourceLocationModel? Location
	);

	/// <summary>Names of the pipeline steps, so tests can read the incremental run reason of each.</summary>
	internal static class TrackingNames
	{
		public const string ContextModel = nameof(ContextModel);
		public const string EmissionModel = nameof(EmissionModel);
		public const string AllModels = nameof(AllModels);
		public const string Plans = nameof(Plans);
		public const string ContextEmission = nameof(ContextEmission);
		public const string Anchors = nameof(Anchors);
		public const string AiEnrichments = nameof(AiEnrichments);
		public const string MisuseFindings = nameof(MisuseFindings);
		public const string Problems = nameof(Problems);
		public const string OldLanguageVersion = nameof(OldLanguageVersion);
	}

	private static bool IsCandidateContextClass(SyntaxNode node) => node is TypeDeclarationSyntax;

	private static ContextMappingModel? GetContextModel(GeneratorAttributeSyntaxContext context, CancellationToken ct)
	{
		if (context.TargetSymbol is not INamedTypeSymbol contextSymbol)
			return null;

		var contextAttr = context.Attributes.FirstOrDefault();
		if (contextAttr == null)
			return null;

		INamedTypeSymbol? jsonContextSymbol = null;
		var jsonContextArg = contextAttr.NamedArguments.FirstOrDefault(a => a.Key == "JsonContext");
		if (jsonContextArg.Key != null && jsonContextArg.Value.Value is INamedTypeSymbol jcs)
			jsonContextSymbol = jcs;

		var stjConfig = StjContextAnalyzer.Analyze(jsonContextSymbol);

		// What stops the context from being generated at all: reported where the context is, nothing is emitted for it
		var (containingTypes, contextPath) = ContainerPath(contextSymbol);
		var problems = ImmutableArray.CreateBuilder<ContextProblem>();
		var contextLocation = SourceLocationModel.From(contextSymbol.Locations.FirstOrDefault());
		if (contextSymbol.TypeKind != TypeKind.Class || contextSymbol.IsRecord)
		{
			var kind = contextSymbol.IsRecord
				? (contextSymbol.TypeKind == TypeKind.Struct ? "record struct" : "record")
				: contextSymbol.TypeKind.ToString().ToLowerInvariant();
			problems.Add(new ContextProblem("EMAP004", contextPath, kind, string.Empty, contextLocation));
		}
		else
		{
			if (context.TargetNode is TypeDeclarationSyntax declaration && !declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
				problems.Add(new ContextProblem("EMAP003", contextPath, string.Empty, string.Empty, contextLocation));

			for (var container = contextSymbol.ContainingType; container != null; container = container.ContainingType)
			{
				if (
					!container.DeclaringSyntaxReferences.Any(
						r => r.GetSyntax(ct) is BaseTypeDeclarationSyntax d && d.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))
					)
				)
					problems.Add(
						new ContextProblem(
							"EMAP003",
							container.Name,
							string.Empty,
							string.Empty,
							SourceLocationModel.From(container.Locations.FirstOrDefault())
						)
					);
			}
		}

		if (problems.Count > 0)
			return new ContextMappingModel(
				contextSymbol.NamespaceName(),
				contextPath,
				stjConfig,
				ImmutableArray<TypeRegistration>.Empty,
				ContainingTypes: containingTypes,
				Problems: problems.ToImmutable(),
				ContextLocation: contextLocation
			);

		// Capture Compilation once at transform time — used transiently to follow delegated
		// ConfigureAnalysis calls across files. Never stored on model records.
		var compilation = context.SemanticModel.Compilation;

		var registrations = ImmutableArray.CreateBuilder<TypeRegistration>();
		var registrationLocations = new List<SourceLocationModel?>();

		foreach (var attr in contextSymbol.GetAttributes())
		{
			ct.ThrowIfCancellationRequested();

			var attrClassName = attr.AttributeClass?.ToDisplayString();
			if (attrClassName == null)
				continue;

			TypeRegistration? registration = null;
			if (attrClassName.StartsWith(IndexAttributePrefix, StringComparison.Ordinal))
				registration = ProcessIndexAttribute(attr, contextSymbol, stjConfig, compilation, ct);
			else if (attrClassName.StartsWith(DataStreamAttributePrefix, StringComparison.Ordinal))
				registration = ProcessDataStreamAttribute(attr, contextSymbol, stjConfig, "DataStream", compilation, ct);
			else if (attrClassName.StartsWith(WiredStreamAttributePrefix, StringComparison.Ordinal))
				registration = ProcessDataStreamAttribute(attr, contextSymbol, stjConfig, "WiredStream", compilation, ct);

			if (registration != null)
			{
				registrations.Add(registration);
				registrationLocations.Add(SourceLocationModel.From(attr.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation()));
			}
		}

		if (registrations.Count == 0)
			return null;

		ValidateRegistrations(registrations, registrationLocations, contextPath, problems);

		// Detect [AiEnrichment<T>]
		AiEnrichmentModel? aiEnrichment = null;
		SourceLocationModel? aiEnrichmentLocation = null;
		foreach (var attr in contextSymbol.GetAttributes())
		{
			ct.ThrowIfCancellationRequested();

			var attrClassName = attr.AttributeClass?.ToDisplayString();
			if (attrClassName == null || !attrClassName.StartsWith(AiEnrichmentAttributePrefix, StringComparison.Ordinal))
				continue;

			var typeArg = attr.AttributeClass?.TypeArguments.FirstOrDefault();
			if (typeArg is not INamedTypeSymbol documentType)
				continue;

			if (aiEnrichment != null)
				break; // Only one AI enrichment per context (enforced via diagnostic below)

			aiEnrichmentLocation = SourceLocationModel.From(attr.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation());

			var role = GetNamedArg<string>(attr, "Role");
			var lookupIndexName = GetNamedArg<string>(attr, "LookupIndexName");
			var matchField = GetNamedArg<string>(attr, "MatchField");
			var indexVariant = GetNamedArg<string>(attr, "IndexVariant");

			// Resolve the WriteAlias from the matching [Index<T>] registration for this document type.
			// When IndexVariant is specified, only consider the registration with that variant.
			string? writeAlias = null;
			foreach (var reg in registrations)
			{
				if (reg.TypeFullyQualifiedName != documentType.ToDisplayString())
					continue;
				if (indexVariant != null && reg.Variant != indexVariant)
					continue;
				if (reg.IndexConfig?.WriteAlias != null)
				{
					writeAlias = reg.IndexConfig.WriteAlias;
					break;
				}
			}

			aiEnrichment = AiEnrichmentAnalyzer.Analyze(documentType, role, lookupIndexName, writeAlias, matchField, indexVariant, stjConfig, ct);
		}

		return new ContextMappingModel(
			contextSymbol.NamespaceName(),
			contextPath,
			stjConfig,
			registrations.ToImmutable(),
			aiEnrichment,
			aiEnrichmentLocation,
			containingTypes,
			problems.ToImmutable(),
			contextLocation
		);
	}

	/// <summary>The types a context is nested in (outermost first) and the dotted path from the outermost one down to the context.</summary>
	private static (ImmutableArray<ContainingTypeModel> Containing, string Path) ContainerPath(INamedTypeSymbol context)
	{
		var containing = ImmutableArray.CreateBuilder<ContainingTypeModel>();
		for (var container = context.ContainingType; container != null; container = container.ContainingType)
		{
			var keyword = container.IsRecord
				? (container.TypeKind == TypeKind.Struct ? "record struct" : "record")
				: container.TypeKind switch
				{
					TypeKind.Struct => "struct",
					TypeKind.Interface => "interface",
					_ => "class"
				};
			containing.Insert(0, new ContainingTypeModel(keyword, container.Name));
		}

		return (containing.ToImmutable(), string.Join(
			".",
			containing.Select(c => c.Name).Concat(new[]
			{
				context.Name
			})
		));
	}

	/// <summary>
	/// Problems that only show once the registrations are known: a document type registered twice without a variant,
	/// names the generator cannot write into source, and date properties of a type it cannot assign.
	/// </summary>
	private static void ValidateRegistrations(
		ImmutableArray<TypeRegistration>.Builder registrations,
		List<SourceLocationModel?> locations,
		string contextPath,
		ImmutableArray<ContextProblem>.Builder problems
	)
	{
		var resolverNames = new HashSet<string>(StringComparer.Ordinal);
		for (var i = 0; i < registrations.Count; i++)
		{
			var reg = registrations[i];
			var location = locations[i];

			if (!resolverNames.Add(reg.ResolverName))
				problems.Add(new ContextProblem("EMAP006", reg.TypeName, contextPath, string.Empty, location));

			if (!SyntaxFacts.IsValidIdentifier(reg.ResolverName))
				problems.Add(new ContextProblem("EMAP005", reg.ResolverName, "Variant", string.Empty, location));

			foreach (var (value, what) in LiteralValues(reg))
			{
				if (value != null && HasUnsupportedCharacter(value))
					problems.Add(new ContextProblem("EMAP005", value, what, string.Empty, location));
			}

			if (reg.IndexConfig is { } sized)
			{
				// -1 is the default and omits the setting; anything else below 1 shard or below 0 replicas is a typo
				if (sized.Shards is 0 or < -1)
					problems.Add(
						new ContextProblem(
							"EMAP009",
							"Shards",
							sized.Shards.ToString(CultureInfo.InvariantCulture),
							"-1 (omit the setting) or at least 1",
							location
						)
					);
				if (sized.Replicas < -1)
					problems.Add(
						new ContextProblem(
							"EMAP009",
							"Replicas",
							sized.Replicas.ToString(CultureInfo.InvariantCulture),
							"-1 (omit the setting) or at least 0",
							location
						)
					);
			}

			foreach (var (attributeName, propertyName, propertyType) in reg.IngestProperties.DateProperties())
			{
				if (!IsSupportedDateType(propertyType))
					problems.Add(new ContextProblem("EMAP007", attributeName, propertyName, propertyType, location));
			}
		}
	}

	private static IEnumerable<(string? Value, string What)> LiteralValues(TypeRegistration reg)
	{
		if (reg.IndexConfig is { } index)
		{
			yield return (index.Name, "index name");
			yield return (index.NameTemplate, "index name template");
			yield return (index.WriteAlias, "write alias");
			yield return (index.ReadAlias, "read alias");
			yield return (index.DatePattern, "date pattern");
			yield return (index.RefreshInterval, "refresh interval");
			yield return (index.MappingVersion, "mapping version");
		}

		if (reg.DataStreamConfig is { } stream)
		{
			yield return (stream.Type, "data stream type");
			yield return (stream.Dataset, "data stream dataset");
			yield return (stream.Namespace, "data stream namespace");
			yield return (stream.MappingVersion, "mapping version");
		}

		foreach (var name in FieldNames(reg.TypeModel.Properties))
			yield return (name, "field name");
	}

	private static IEnumerable<string> FieldNames(IEnumerable<PropertyMappingModel> properties)
	{
		foreach (var property in properties)
		{
			yield return property.FieldName;
			if (property.NestedType != null)
			{
				foreach (var name in FieldNames(property.NestedType.Properties))
					yield return name;
			}
		}
	}

	/// <summary>A quote or a backslash would end or escape the literal the name is copied into, a control character would break its line.</summary>
	private static bool HasUnsupportedCharacter(string value) => value.Any(c => c is '"' or '\\' || char.IsControl(c));

	private static bool IsSupportedDateType(string type) =>
		type is "System.DateTimeOffset" or "System.DateTimeOffset?" or "System.DateTime" or "System.DateTime?";

	private static TypeRegistration? ProcessIndexAttribute(
		AttributeData attr,
		INamedTypeSymbol contextSymbol,
		StjContextConfig? stjConfig,
		Compilation compilation,
		CancellationToken ct
	)
	{
		var typeArg = attr.AttributeClass?.TypeArguments.FirstOrDefault();
		if (typeArg is not INamedTypeSymbol targetType)
			return null;

		var entityConfig = new EntityConfigModel("Index", "Default");

		var indexConfig = new IndexConfigModel(
			GetNamedArg<string>(attr, "Name"),
			GetNamedArg<string>(attr, "NameTemplate"),
			GetNamedArg<string>(attr, "WriteAlias"),
			GetNamedArg<string>(attr, "ReadAlias"),
			GetNamedArg<string>(attr, "DatePattern"),
			GetNamedArg<int>(attr, "Shards", -1),
			GetNamedArg<int>(attr, "Replicas", -1),
			GetNamedArg<string>(attr, "RefreshInterval"),
			GetNamedArg<bool>(attr, "Dynamic", true),
			GetNamedArg<string>(attr, "MappingVersion"),
			GetNamedArg<bool>(attr, "AiIndex", false)
		);

		var ingestProperties = AnalyzeIngestProperties(targetType, stjConfig);
		ExtractConfigAndVariant(attr, out var configClassName, out var configTypeSymbol, out var variant);

		return BuildTypeRegistration(
			targetType,
			contextSymbol,
			stjConfig,
			indexConfig,
			null,
			entityConfig,
			ingestProperties,
			configClassName,
			configTypeSymbol,
			variant,
			compilation,
			ct
		);
	}

	private static TypeRegistration? ProcessDataStreamAttribute(
		AttributeData attr,
		INamedTypeSymbol contextSymbol,
		StjContextConfig? stjConfig,
		string entityTarget,
		Compilation compilation,
		CancellationToken ct
	)
	{
		var typeArg = attr.AttributeClass?.TypeArguments.FirstOrDefault();
		if (typeArg is not INamedTypeSymbol targetType)
			return null;

		var dataStreamModeValue = GetNamedEnumArg(attr, "DataStreamMode", "Default");
		var ingestEndpointValue = entityTarget == "WiredStream" ? GetNamedEnumArg(attr, "IngestEndpoint", "Logs") : "Logs";
		var entityConfig = new EntityConfigModel(entityTarget, dataStreamModeValue, ingestEndpointValue);

		var type = GetNamedArg<string>(attr, "Type");
		var dataset = GetNamedArg<string>(attr, "Dataset");

		DataStreamConfigModel? dataStreamConfig = null;
		if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(dataset))
		{
			dataStreamConfig = new DataStreamConfigModel(
				type!,
				dataset!,
				GetNamedArg<string>(attr, "Namespace"),
				GetNamedArg<string>(attr, "MappingVersion"),
				GetNamedArg<bool>(attr, "AiIndex", false)
			);
		}

		var ingestProperties = AnalyzeIngestProperties(targetType, stjConfig);
		ExtractConfigAndVariant(attr, out var configClassName, out var configTypeSymbol, out var variant);

		return BuildTypeRegistration(
			targetType,
			contextSymbol,
			stjConfig,
			null,
			dataStreamConfig,
			entityConfig,
			ingestProperties,
			configClassName,
			configTypeSymbol,
			variant,
			compilation,
			ct
		);
	}

	private static void ExtractConfigAndVariant(AttributeData attr, out string? configClassName, out INamedTypeSymbol? configTypeSymbol, out string? variant)
	{
		configClassName = null;
		configTypeSymbol = null;
		var configArg = attr.NamedArguments.FirstOrDefault(a => a.Key == "Configuration");
		if (configArg.Key != null && configArg.Value.Value is INamedTypeSymbol configType)
		{
			configClassName = configType.ToDisplayString();
			configTypeSymbol = configType;
		}
		variant = GetNamedArg<string>(attr, "Variant");
	}

	private const string JsonPropertyNameAttributeName = "System.Text.Json.Serialization.JsonPropertyNameAttribute";

	private static IngestPropertyModel AnalyzeIngestProperties(INamedTypeSymbol targetType, StjContextConfig? stjConfig = null)
	{
		string? idPropName = null, idPropType = null;
		string? contentHashPropName = null, contentHashPropType = null, contentHashFieldName = null;
		string? timestampPropName = null, timestampPropType = null;
		string? batchIndexDatePropName = null, batchIndexDateFieldName = null;
		string? lastUpdatedPropName = null, lastUpdatedFieldName = null;
		string? batchIndexDatePropType = null, lastUpdatedPropType = null;
		var idIsValueType = false;
		var contentHashIsValueType = false;

		// Walk the full inheritance chain so attributes declared on a base class
		// (e.g. [BatchIndexDate] on a property in a parent type) are visible to derived types.
		// GetMembers() returns only directly declared members, so we must traverse BaseType
		// ourselves. Most-derived wins: once a field is found we stop searching for it.
		var type = targetType;
		while (type != null && type.SpecialType == SpecialType.None)
		{
			foreach (var member in type.GetMembers())
			{
				if (member is not IPropertySymbol prop)
					continue;

				foreach (var propAttr in prop.GetAttributes())
				{
					var attrName = propAttr.AttributeClass?.ToDisplayString();
					if (attrName == IdAttributeName && idPropName == null)
					{
						idPropName = prop.Name;
						idPropType = prop.Type.ToDisplayString();
						idIsValueType = IsNonNullableValueType(prop.Type);
					}
					else if (attrName == ContentHashAttributeName && contentHashPropName == null)
					{
						contentHashPropName = prop.Name;
						contentHashPropType = prop.Type.ToDisplayString();
						contentHashIsValueType = IsNonNullableValueType(prop.Type);
						contentHashFieldName = ResolveJsonFieldName(prop, stjConfig);
					}
					else if (attrName == TimestampAttributeName && timestampPropName == null)
					{
						timestampPropName = prop.Name;
						timestampPropType = prop.Type.ToDisplayString();
					}
					else if (attrName == BatchIndexDateAttributeName && batchIndexDatePropName == null)
					{
						batchIndexDatePropName = prop.Name;
						batchIndexDatePropType = prop.Type.ToDisplayString();
						batchIndexDateFieldName = ResolveJsonFieldName(prop, stjConfig);
					}
					else if (attrName == LastUpdatedAttributeName && lastUpdatedPropName == null)
					{
						lastUpdatedPropName = prop.Name;
						lastUpdatedPropType = prop.Type.ToDisplayString();
						lastUpdatedFieldName = ResolveJsonFieldName(prop, stjConfig);
					}
				}
			}

			type = type.BaseType;
		}

		return new IngestPropertyModel(
			idPropName,
			idPropType,
			contentHashPropName,
			contentHashPropType,
			contentHashFieldName,
			timestampPropName,
			timestampPropType,
			batchIndexDatePropName,
			batchIndexDateFieldName,
			lastUpdatedPropName,
			lastUpdatedFieldName,
			batchIndexDatePropType,
			lastUpdatedPropType,
			idIsValueType,
			contentHashIsValueType
		);
	}

	private static bool IsNonNullableValueType(ITypeSymbol type) => type.IsValueType && type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;

	private static string ResolveJsonFieldName(IPropertySymbol prop, StjContextConfig? stjConfig) =>
		prop
			.GetAttributes()
			.Where(a => a.AttributeClass?.ToDisplayString() == JsonPropertyNameAttributeName)
			.Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
			.FirstOrDefault() ?? Analysis.TypeAnalyzer.ApplyNamingPolicy(prop.Name, stjConfig?.PropertyNamingPolicy ?? Model.NamingPolicy.Unspecified);

	/// <summary>
	/// Checks whether the given type implements IConfigureElasticsearch&lt;TDocument&gt;
	/// for the specified document type.
	/// </summary>
	private static bool ImplementsConfigureElasticsearch(INamedTypeSymbol typeSymbol, INamedTypeSymbol documentType)
	{
		var expectedInterface = $"{ConfigureElasticsearchInterfacePrefix}{documentType.ToDisplayString()}>";
		return typeSymbol.AllInterfaces.Any(i => i.ToDisplayString() == expectedInterface);
	}

	private static TypeRegistration? BuildTypeRegistration(
		INamedTypeSymbol targetType,
		INamedTypeSymbol contextSymbol,
		StjContextConfig? stjConfig,
		IndexConfigModel? indexConfig,
		DataStreamConfigModel? dataStreamConfig,
		EntityConfigModel entityConfig,
		IngestPropertyModel ingestProperties,
		string? configClassName,
		INamedTypeSymbol? configTypeSymbol,
		string? variant,
		Compilation compilation,
		CancellationToken ct
	)
	{
		var typeModel = TypeAnalyzer.Analyze(targetType, stjConfig, indexConfig, dataStreamConfig, ct);
		if (typeModel == null)
			return null;

		// Resolve the IConfigureElasticsearch<T> implementation.
		// Priority:
		//   1. Context-level methods (Configure{ResolverName}Analysis / Configure{ResolverName}Mappings)
		//   2. Configuration class (from attribute) implementing IConfigureElasticsearch<T>
		//   3. Entity type itself implementing IConfigureElasticsearch<T>

		var resolverName = string.IsNullOrEmpty(variant) ? targetType.Name : $"{targetType.Name}{variant}";

		// --- Priority 1: Context-level methods ---
		var contextConfigureAnalysis = contextSymbol
			.GetMembers($"Configure{resolverName}Analysis")
			.OfType<IMethodSymbol>()
			.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);

		if (contextConfigureAnalysis == null && !string.IsNullOrEmpty(variant))
		{
			contextConfigureAnalysis = contextSymbol
				.GetMembers($"Configure{targetType.Name}Analysis")
				.OfType<IMethodSymbol>()
				.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);
		}

		var contextConfigureMappings = contextSymbol
			.GetMembers($"Configure{resolverName}Mappings")
			.OfType<IMethodSymbol>()
			.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);

		if (contextConfigureMappings == null && !string.IsNullOrEmpty(variant))
		{
			contextConfigureMappings = contextSymbol
				.GetMembers($"Configure{targetType.Name}Mappings")
				.OfType<IMethodSymbol>()
				.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);
		}

		// --- Priority 2: Configuration class implementing IConfigureElasticsearch<T> ---
		var configClassImplementsInterface = false;
		if (configTypeSymbol != null)
			configClassImplementsInterface = ImplementsConfigureElasticsearch(configTypeSymbol, targetType);

		// Legacy fallback: static methods on the config class (for backward compat)
		IMethodSymbol? configClassAnalysis = null;
		IMethodSymbol? configClassMappings = null;
		if (configTypeSymbol != null && !configClassImplementsInterface)
		{
			configClassAnalysis = configTypeSymbol
				.GetMembers("ConfigureAnalysis")
				.OfType<IMethodSymbol>()
				.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);

			configClassMappings = configTypeSymbol
				.GetMembers("ConfigureMappings")
				.OfType<IMethodSymbol>()
				.FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1);
		}

		// --- Priority 3: Entity type itself implementing IConfigureElasticsearch<T> ---
		var entityImplementsInterface = ImplementsConfigureElasticsearch(targetType, targetType);

		// --- Detect Configure* methods on the type itself (legacy fallback) ---
		var hasConfigureAnalysisOnType = typeModel.HasConfigureAnalysis;
		var hasConfigureMappingsOnType = typeModel.HasConfigureMappings;

		// --- Build ConfigureAnalysis reference ---
		// Priority: context > config class (interface) > config class (legacy static) > entity (interface) > entity (legacy static)
		string? configureAnalysisRef = null;
		AnalysisComponentsModel analysisComponents;
		// When analysis is discovered via delegation (the ConfigureAnalysis method calls a shared
		// factory), we record the anchor so emitters can produce a base-type-anchored accessor.
		bool analysisViaDelegate = false;

		if (contextConfigureAnalysis != null)
		{
			configureAnalysisRef = $"global::{contextSymbol.ToDisplayString()}.{contextConfigureAnalysis.Name}";
			analysisComponents = ConfigureAnalysisParser.ParseFromMethod(contextConfigureAnalysis, compilation, ct);
		}
		else if (configClassImplementsInterface)
		{
			configureAnalysisRef = $"_configureElasticsearch_ConfigureAnalysis";
			analysisComponents = configTypeSymbol != null
				? ParseAnalysisFromConfigureMethod(configTypeSymbol, compilation, ct, out analysisViaDelegate)
				: AnalysisComponentsModel.Empty;
		}
		else if (configClassAnalysis != null)
		{
			configureAnalysisRef = $"global::{configTypeSymbol!.ToDisplayString()}.ConfigureAnalysis";
			analysisComponents = ConfigureAnalysisParser.ParseFromMethod(configClassAnalysis, compilation, ct);
		}
		else if (entityImplementsInterface)
		{
			configureAnalysisRef = $"_configureElasticsearch_ConfigureAnalysis";
			analysisComponents = ParseAnalysisFromConfigureMethod(targetType, compilation, ct, out analysisViaDelegate);
		}
		else if (hasConfigureAnalysisOnType)
		{
			configureAnalysisRef = $"global::{targetType.ToDisplayString()}.ConfigureAnalysis";
			analysisComponents = typeModel.AnalysisComponents;
		}
		else
		{
			analysisComponents = AnalysisComponentsModel.Empty;
		}

		// --- Determine analysis anchor ---
		// When analysis was found via delegation to a shared factory, anchor the generated keys
		// to the nearest user-defined base type so generic code can reference them without
		// knowing the concrete document type. This mirrors the #185 base-type-extension pattern.
		AnalysisAnchorModel? analysisAnchor = null;
		if (analysisViaDelegate && analysisComponents.HasAnyComponents)
		{
			var baseType = targetType.BaseType;
			while (baseType != null && baseType.SpecialType != SpecialType.None)
				baseType = baseType.BaseType;

			if (baseType != null && baseType.SpecialType == SpecialType.None)
			{
				analysisAnchor = new AnalysisAnchorModel(baseType.Name, baseType.NamespaceName(), baseType.ToDisplayString());
			}
		}

		// --- Build ConfigureMappings info ---
		var hasConfigureMappings = contextConfigureMappings != null || configClassImplementsInterface || configClassMappings != null ||
			entityImplementsInterface || hasConfigureMappingsOnType;

		// Context-level static method reference (only set for context-level methods)
		var contextConfigureMappingsRef = contextConfigureMappings != null
			? $"global::{contextSymbol.ToDisplayString()}.{contextConfigureMappings.Name}"
			: null;

		// --- Detect IndexSettings ---
		// Priority: context > configuration class (interface) > configuration class (legacy) > entity
		string? indexSettingsRef = null;

		var contextIndexSettings = contextSymbol.GetMembers($"{resolverName}IndexSettings").OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic);

		if (contextIndexSettings == null && !string.IsNullOrEmpty(variant))
		{
			contextIndexSettings = contextSymbol.GetMembers($"{targetType.Name}IndexSettings").OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic);
		}

		if (contextIndexSettings != null)
		{
			indexSettingsRef = $"global::{contextSymbol.ToDisplayString()}.{contextIndexSettings.Name}";
		}
		else if (configClassImplementsInterface || entityImplementsInterface)
		{
			indexSettingsRef = "_configureElasticsearch_IndexSettings";
		}
		else if (configTypeSymbol != null)
		{
			var configIndexSettings = configTypeSymbol.GetMembers("IndexSettings").OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic);
			if (configIndexSettings != null)
				indexSettingsRef = $"global::{configTypeSymbol.ToDisplayString()}.IndexSettings";
		}

		if (indexSettingsRef == null)
		{
			var typeIndexSettings = targetType.GetMembers("IndexSettings").OfType<IPropertySymbol>().FirstOrDefault(p => p.IsStatic);
			if (typeIndexSettings != null)
				indexSettingsRef = $"global::{targetType.ToDisplayString()}.IndexSettings";
		}

		// Determine the actual configuration class name for the interface path.
		// When the entity itself implements the interface and no explicit Configuration is set,
		// use the entity type as the configuration class.
		var resolvedConfigClassName = configClassName;
		if (resolvedConfigClassName == null && entityImplementsInterface)
			resolvedConfigClassName = targetType.ToDisplayString();

		// --- Detect AddField/AddProperty misuse in ConfigureMappings ---
		var misuseFindings = DetectMappingMisuse(
			typeModel,
			targetType,
			contextConfigureMappings,
			configTypeSymbol,
			configClassImplementsInterface,
			configClassMappings,
			entityImplementsInterface,
			ct
		);

		return new TypeRegistration(
			targetType.Name,
			targetType.ToDisplayString(),
			typeModel,
			indexConfig,
			dataStreamConfig,
			entityConfig,
			ingestProperties,
			resolvedConfigClassName,
			configureAnalysisRef,
			hasConfigureMappings,
			contextConfigureMappingsRef,
			analysisComponents,
			variant,
			indexSettingsRef,
			misuseFindings,
			analysisAnchor
		);
	}

	/// <summary>
	/// Builds a field-name → field-type map from the top-level properties of the type model
	/// and runs the misuse parser against the applicable ConfigureMappings method(s).
	/// </summary>
	private static ImmutableArray<MappingMisuseFinding> DetectMappingMisuse(
		TypeMappingModel typeModel,
		INamedTypeSymbol targetType,
		IMethodSymbol? contextConfigureMappings,
		INamedTypeSymbol? configTypeSymbol,
		bool configClassImplementsInterface,
		IMethodSymbol? configClassMappings,
		bool entityImplementsInterface,
		CancellationToken ct
	)
	{
		// Build the field-name → field-type map from known model properties.
		var fieldNameToType = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var prop in typeModel.Properties)
		{
			if (!prop.IsIgnored)
				fieldNameToType[prop.FieldName] = prop.FieldType;
		}

		if (fieldNameToType.Count == 0)
			return ImmutableArray<MappingMisuseFinding>.Empty;

		var allFindings = ImmutableArray.CreateBuilder<MappingMisuseFinding>();

		// Context-level static method (Priority 1)
		if (contextConfigureMappings != null)
		{
			allFindings.AddRange(AddPropertyFieldMisuseParser.Parse(contextConfigureMappings, fieldNameToType, ct));
			return allFindings.ToImmutable();
		}

		// Configuration class via interface (Priority 2a)
		if (configClassImplementsInterface && configTypeSymbol != null)
		{
			var method = configTypeSymbol.GetMembers("ConfigureMappings").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1);
			if (method != null)
				allFindings.AddRange(AddPropertyFieldMisuseParser.Parse(method, fieldNameToType, ct));
			return allFindings.ToImmutable();
		}

		// Configuration class legacy static method (Priority 2b)
		if (configClassMappings != null)
		{
			allFindings.AddRange(AddPropertyFieldMisuseParser.Parse(configClassMappings, fieldNameToType, ct));
			return allFindings.ToImmutable();
		}

		// Entity type via interface (Priority 3)
		if (entityImplementsInterface)
		{
			var method = targetType.GetMembers("ConfigureMappings").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1);
			if (method != null)
				allFindings.AddRange(AddPropertyFieldMisuseParser.Parse(method, fieldNameToType, ct));
		}

		return allFindings.ToImmutable();
	}

	private static AnalysisComponentsModel ParseAnalysisFromConfigureMethod(
		INamedTypeSymbol typeSymbol,
		Compilation compilation,
		CancellationToken ct,
		out bool viaDelegate
	)
	{
		viaDelegate = false;
		var method = typeSymbol.GetMembers("ConfigureAnalysis").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == 1);

		if (method == null)
			return AnalysisComponentsModel.Empty;

		// Detect delegation: the method delegates when it has at least one invocation that
		// resolves to a user-authored method with source (i.e. not just returning the parameter).
		viaDelegate = MethodDelegatesAnalysis(method, compilation, ct);

		return ConfigureAnalysisParser.ParseFromMethod(method, compilation, ct);
	}

	/// <summary>
	/// Returns true when the method contains an invocation that resolves to a user-authored
	/// method with source code (i.e. it delegates rather than authoring analysis inline).
	/// A pass-through (<c>=> analysis</c>) or a purely-inline fluent chain has no such calls.
	/// </summary>
	private static bool MethodDelegatesAnalysis(IMethodSymbol method, Compilation compilation, CancellationToken ct)
	{
		const string analysisBuilderTypeName = "Elastic.Mapping.Analysis.AnalysisBuilder";

		foreach (var syntaxRef in method.DeclaringSyntaxReferences)
		{
			ct.ThrowIfCancellationRequested();

			// The IDE may hand generators a partial/frozen compilation (e.g. while a solution is
			// still loading) that doesn't contain every syntax tree a symbol's declaring references
			// point to. Guard against that instead of letting GetSemanticModel throw.
			if (!compilation.ContainsSyntaxTree(syntaxRef.SyntaxTree))
				continue;

			var methodSyntax = syntaxRef.GetSyntax(ct);
			var semanticModel = compilation.GetSemanticModel(syntaxRef.SyntaxTree);

			foreach (var invocation in methodSyntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				var invokedSymbolInfo = semanticModel.GetSymbolInfo(invocation, ct);
				if (invokedSymbolInfo.Symbol is not IMethodSymbol invokedMethod)
					continue;

				// Skip AnalysisBuilder fluent methods (they are registration calls, not delegation)
				if (invokedMethod.ContainingType?.ToDisplayString() == analysisBuilderTypeName)
					continue;

				// Any user method with source = delegation
				if (invokedMethod.DeclaringSyntaxReferences.Length > 0)
					return true;
			}
		}

		return false;
	}

	private static readonly DiagnosticDescriptor DuplicateAiEnrichmentDiagnostic = new(
		"ELASTIC001",
		"Duplicate AI enrichment for entity",
		"Only one [AiEnrichment<{0}>] is allowed across all mapping contexts. Remove the duplicate from '{1}'.",
		"Elastic.Mapping",
		DiagnosticSeverity.Error,
		isEnabledByDefault: true
	);

	/// <summary>
	/// Adds a source file. Two contexts or documents with the same simple name in different namespaces would
	/// otherwise produce the same hint name, which throws and takes the whole generator down.
	/// </summary>
	private static void AddUnique(SourceProductionContext context, HashSet<string> hintNames, string? ns, string hintName, string source)
	{
		var name = hintName;
		if (!hintNames.Add(name))
		{
			name = string.IsNullOrEmpty(ns) ? hintName : $"{ns}.{hintName}";
			for (var i = 2; !hintNames.Add(name); i++)
				name = $"{(string.IsNullOrEmpty(ns) ? hintName : $"{ns}.{hintName}")}.{i}";
		}

		context.AddSource(name, source);
	}

	private static void ReportMisuse(SourceProductionContext context, EquatableArray<MappingMisuseFinding> findings)
	{
		foreach (var finding in findings)
		{
			var descriptor = finding.DiagnosticId == "EMAP001" ? MappingDiagnostics.AddFieldOnObjectParent : MappingDiagnostics.AddPropertyOnLeafParent;

			// Reconstruct the source location from the serialised span so the IDE
			// can point at the string-literal argument in the ConfigureMappings method.
			var location = !string.IsNullOrEmpty(finding.FilePath)
				? Location.Create(
					finding.FilePath,
					new TextSpan(finding.SpanStart, finding.SpanLength),
					new LinePositionSpan(new LinePosition(finding.StartLine, finding.StartCharacter), new LinePosition(finding.EndLine, finding.EndCharacter))
				)
				: Location.None;

			context.ReportDiagnostic(
				Diagnostic.Create(descriptor, location, finding.ParentFieldName, finding.FullPath, finding.ChildSegment, finding.ParentFieldType)
			);
		}
	}

	private static void ReportProblems(SourceProductionContext context, EquatableArray<ContextProblem> problems)
	{
		foreach (var problem in problems)
		{
			var descriptor = problem.Id switch
			{
				"EMAP003" => MappingDiagnostics.ContextMustBePartial,
				"EMAP004" => MappingDiagnostics.ContextMustBeClass,
				"EMAP005" => MappingDiagnostics.UnsupportedCharacter,
				"EMAP006" => MappingDiagnostics.DuplicateRegistration,
				"EMAP007" => MappingDiagnostics.UnsupportedDatePropertyType,
				"EMAP008" => MappingDiagnostics.LanguageVersionTooLow,
				"EMAP009" => MappingDiagnostics.InvalidShardCount,
				_ => throw new InvalidOperationException($"No descriptor for {problem.Id}")
			};
			context.ReportDiagnostic(Diagnostic.Create(descriptor, problem.Location?.ToLocation() ?? Location.None, problem.Arg0, problem.Arg1, problem.Arg2));
		}
	}

	private static string HintName(string? ns, string hintName, bool qualify) => qualify && !string.IsNullOrEmpty(ns) ? $"{ns}.{hintName}" : hintName;

	private static void EmitAnchors(SourceProductionContext context, EquatableArray<AnchorEmission> emissions)
	{
		var hintNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var emission in emissions)
		{
			var anchor = emission.Anchor;
			var anchoredAnalysisSource = AnalysisNamesEmitter.EmitBaseAnchored(anchor.Namespace, anchor.Name, emission.Components);
			AddUnique(context, hintNames, anchor.Namespace, $"{anchor.Name}Analysis.g.cs", anchoredAnalysisSource);

			var anchoredExtSource = MappingsBuilderEmitter.EmitBaseAnchoredAnalysisExtensions(
				anchor.Namespace,
				anchor.Name,
				anchor.FullyQualifiedName,
				emission.Components
			);
			AddUnique(context, hintNames, anchor.Namespace, $"{anchor.Name}AnalysisExtensions.g.cs", anchoredExtSource);
		}
	}

	/// <summary>Only one <c>[AiEnrichment&lt;T&gt;]</c> per document type across all contexts: the first context in name order keeps it.</summary>
	private static void ReportDuplicateAiEnrichment(SourceProductionContext context, ImmutableArray<AiEnrichmentUse> uses)
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var use in uses.OrderBy(u => u.Namespace, StringComparer.Ordinal).ThenBy(u => u.ContextTypeName, StringComparer.Ordinal))
		{
			if (seen.Add(use.DocumentTypeFullyQualifiedName))
				continue;

			context.ReportDiagnostic(
				Diagnostic.Create(DuplicateAiEnrichmentDiagnostic, use.Location?.ToLocation() ?? Location.None, use.DocumentTypeName, use.ContextTypeName)
			);
		}
	}

	private static void EmitContext(SourceProductionContext context, ContextEmission emission)
	{
		var (model, plan) = emission;

		// a context with a problem is reported, not generated: the code would not compile and bury the real message
		if (model.Problems.Length > 0)
			return;

		var hintNames = new HashSet<string>(StringComparer.Ordinal);
		var nestedTypes = plan.NestedTypes.ToDictionary(n => n.TypeName);

		AddUnique(
			context,
			hintNames,
			model.Namespace,
			HintName(model.Namespace, $"{model.ContextTypeName}.g.cs", plan.QualifyHints),
			ContextEmitter.Emit(model)
		);

		for (var i = 0; i < model.TypeRegistrations.Length; i++)
		{
			var reg = model.TypeRegistrations[i];
			var regPlan = plan.Registrations[i];

			if (regPlan.EmitExtensions)
			{
				var source = MappingsBuilderEmitter.EmitForContext(model, reg, new HashSet<string>(regPlan.ExtensionNestedBuilders), nestedTypes);
				AddUnique(
					context,
					hintNames,
					model.Namespace,
					HintName(model.Namespace, $"{model.ContextTypeName}.{reg.TypeName}MappingsExtensions.g.cs", plan.QualifyHints),
					source
				);
			}

			// Generic-constrained extension methods for base-type properties, once per base type.
			foreach (var basePlan in regPlan.BaseExtensions)
			{
				var group = EmissionPlanner.BaseGroups(reg).First(g => g.Key == basePlan.DeclaringTypeFullyQualifiedName);
				var declaringName = group.First().DeclaringTypeName!;
				var declaringNs = group.First().DeclaringTypeNamespace ?? string.Empty;
				var source = MappingsBuilderEmitter.EmitBaseExtensionsClass(
					declaringNs,
					declaringName,
					group.Key,
					group.ToList(),
					new HashSet<string>(basePlan.NestedBuilders),
					nestedTypes
				);
				AddUnique(context, hintNames, declaringNs, HintName(declaringNs, $"{declaringName}MappingsExtensions.g.cs", basePlan.QualifyHint), source);
			}

			// Analysis anchored to a base type is emitted once per anchor (EmitAnchors), not per context.
			if (reg.AnalysisAnchor == null)
			{
				var analysisNamesSource = AnalysisNamesEmitter.EmitForContext(model, reg);
				if (analysisNamesSource != null)
					AddUnique(
						context,
						hintNames,
						model.Namespace,
						HintName(model.Namespace, $"{model.ContextTypeName}.{reg.ResolverName}Analysis.g.cs", plan.QualifyHints),
						analysisNamesSource
					);
			}
		}

		if (model.AiEnrichment != null)
		{
			var aiSource = AiEnrichmentEmitter.Emit(model, model.AiEnrichment);
			AddUnique(
				context,
				hintNames,
				model.Namespace,
				HintName(model.Namespace, $"{model.ContextTypeName}.AiEnrichment.g.cs", plan.QualifyHints),
				aiSource
			);
		}
	}

	private static T? GetNamedArg<T>(AttributeData attr, string name, T? defaultValue = default)
	{
		var arg = attr.NamedArguments.FirstOrDefault(a => a.Key == name);
		if (arg.Key == null)
			return defaultValue;

		return arg.Value.Value is T value ? value : defaultValue;
	}

	private static string GetNamedEnumArg(AttributeData attr, string name, string defaultValue)
	{
		var arg = attr.NamedArguments.FirstOrDefault(a => a.Key == name);
		if (arg.Key == null)
			return defaultValue;

		if (arg.Value.Value is int intValue)
		{
			var enumType = arg.Value.Type;
			if (enumType != null)
			{
				foreach (var member in enumType.GetMembers())
				{
					if (member is IFieldSymbol field && field.HasConstantValue && field.ConstantValue is int fieldVal && fieldVal == intValue)
						return field.Name;
				}
			}
			return intValue.ToString();
		}

		return defaultValue;
	}
}
