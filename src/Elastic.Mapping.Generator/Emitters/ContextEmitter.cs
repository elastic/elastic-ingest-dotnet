// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;
using System.Text.RegularExpressions;
using Elastic.Mapping.Generator.Model;

namespace Elastic.Mapping.Generator.Emitters;

/// <summary>
/// Emits the mapping context partial class with nested resolver classes.
/// </summary>
internal static class ContextEmitter
{
	private const string MappingsBuilderFqn = "global::Elastic.Mapping.Mappings.MappingsBuilder";
	private const string IConfigureElasticsearchFqn = "global::Elastic.Mapping.IConfigureElasticsearch";

	private static readonly HashSet<string> WellKnownPlaceholders = new(StringComparer.OrdinalIgnoreCase)
	{
		"env",
		"environment",
		"namespace"
	};

	private record TemplatePlaceholder(string Name, bool IsWellKnown);

	private static List<TemplatePlaceholder> ParseTemplatePlaceholders(string template)
	{
		var placeholders = new List<TemplatePlaceholder>();
		foreach (Match match in Regex.Matches(template, @"\{(\w+)\}"))
		{
			var name = match.Groups[1].Value;
			var isWellKnown = WellKnownPlaceholders.Contains(name);
			if (placeholders.All(p => !p.Name.Equals(name, StringComparison.Ordinal)))
				placeholders.Add(new TemplatePlaceholder(name, isWellKnown));
		}
		return placeholders.OrderBy(p => p.IsWellKnown).ThenBy(p => p.Name).ToList();
	}

	private static bool IsTemplated(TypeRegistration reg) => !string.IsNullOrEmpty(reg.IndexConfig?.NameTemplate);

	public static string Emit(ContextMappingModel model)
	{
		var sb = new StringBuilder();

		SharedEmitterHelpers.EmitHeader(sb);
		EmitNamespace(sb, model);

		return sb.ToString();
	}

	private static void EmitNamespace(StringBuilder sb, ContextMappingModel model)
	{
		if (!string.IsNullOrEmpty(model.Namespace))
		{
			sb.AppendLine($"namespace {model.Namespace};");
			sb.AppendLine();
		}

		SharedEmitterHelpers.EmitInContainingTypes(sb, model.ContainingTypes, inner => EmitContextClass(inner, model));
	}

	private static void EmitContextClass(StringBuilder sb, ContextMappingModel model)
	{
		sb.AppendLine($"static partial class {model.ContextClassName}");
		sb.AppendLine("{");

		// Emit nested resolver classes
		foreach (var reg in model.TypeRegistrations)
		{
			EmitResolverClass(sb, model, reg, "\t");
			sb.AppendLine();
		}

		// Emit static resolver properties
		foreach (var reg in model.TypeRegistrations)
		{
			sb.AppendLine($"\t/// <summary>Elasticsearch resolver for {reg.ResolverName}.</summary>");
			sb.AppendLine($"\t{(reg.TypeModel.IsPublic ? "public" : "internal")} static {reg.ResolverName}Resolver {reg.ResolverName} {{ get; }} = new();");
			sb.AppendLine();
		}

		// Emit All as IReadOnlyDictionary<Type, TypeFieldMetadata>
		// Deduplicate by type — variants of the same type share identical field metadata
		sb.AppendLine("\t/// <summary>Type field metadata for all registered document types.</summary>");
		sb.AppendLine(
			"\tpublic static global::System.Collections.Generic.IReadOnlyDictionary<global::System.Type, global::Elastic.Mapping.TypeFieldMetadata> All { get; } ="
		);
		sb.AppendLine("\t\tnew global::System.Collections.Generic.Dictionary<global::System.Type, global::Elastic.Mapping.TypeFieldMetadata>");
		sb.AppendLine("\t\t{");
		var emittedTypes = new HashSet<string>();
		foreach (var reg in model.TypeRegistrations)
		{
			if (emittedTypes.Add(reg.TypeFullyQualifiedName))
				sb.AppendLine($"\t\t\t[typeof(global::{reg.TypeFullyQualifiedName})] = {reg.ResolverName}.GetTypeFieldMetadata(),");
		}
		sb.AppendLine("\t\t};");
		sb.AppendLine();

		// Emit Instance property
		sb.AppendLine("\t/// <summary>Mapping context instance for DI registration.</summary>");
		sb.AppendLine("\tpublic static global::Elastic.Mapping.IElasticsearchMappingContext Instance { get; } = new _MappingContext();");
		sb.AppendLine();

		// Emit RegisterServiceProvider
		EmitRegisterServiceProvider(sb, model, "\t");
		sb.AppendLine();

		// Emit _MappingContext nested class
		EmitMappingContextClass(sb, model, "\t");

		sb.AppendLine("}");
	}

	private static void EmitRegisterServiceProvider(StringBuilder sb, ContextMappingModel model, string indent)
	{
		var registrationsWithConfig = model.TypeRegistrations.Where(r => r.ConfigurationClassName != null).ToList();

		if (registrationsWithConfig.Count == 0)
			return;

		sb.AppendLine($"{indent}/// <summary>");
		sb.AppendLine($"{indent}/// Registers an <see cref=\"global::System.IServiceProvider\"/> to resolve");
		sb.AppendLine($"{indent}/// <see cref=\"{IConfigureElasticsearchFqn}{{TDocument}}\"/> implementations from DI.");
		sb.AppendLine($"{indent}/// Call before first access to mapping JSON for DI-based configuration to take effect.");
		sb.AppendLine($"{indent}/// </summary>");
		sb.AppendLine($"{indent}public static void RegisterServiceProvider(global::System.IServiceProvider serviceProvider)");
		sb.AppendLine($"{indent}{{");

		foreach (var reg in registrationsWithConfig)
		{
			var typeFqn = reg.TypeFullyQualifiedName;
			sb.AppendLine(
				$"{indent}\t{reg.ResolverName}Resolver._configOverride = serviceProvider.GetService(typeof({IConfigureElasticsearchFqn}<global::{typeFqn}>)) as {IConfigureElasticsearchFqn}<global::{typeFqn}>;"
			);
		}

		sb.AppendLine($"{indent}}}");
	}

	private static void EmitResolverClass(StringBuilder sb, ContextMappingModel model, TypeRegistration reg, string indent)
	{
		var typeModel = reg.TypeModel;
		var typeFqn = reg.TypeFullyQualifiedName;
		var configInterfaceType = $"{IConfigureElasticsearchFqn}<global::{typeFqn}>";

		var settingsJson = SharedEmitterHelpers.GenerateSettingsJson(typeModel);
		var mappingsJson = SharedEmitterHelpers.GenerateMappingsJson(typeModel);
		var indexJson = SharedEmitterHelpers.GenerateIndexJson(settingsJson, mappingsJson);

		var hasInterfaceConfig = reg.ConfigurationClassName != null;
		var templated = IsTemplated(reg);

		sb.AppendLine($"{indent}/// <summary>Generated Elasticsearch resolver for {reg.ResolverName}.</summary>");
		// the resolver exposes the document type in its members, so it cannot be more accessible than the type
		sb.AppendLine(
			$"{indent}{(typeModel.IsPublic ? "public" : "internal")} sealed class {reg.ResolverName}Resolver : global::Elastic.Mapping.IStaticMappingResolver<global::{typeFqn}>"
		);
		sb.AppendLine($"{indent}{{");

		// Config override field for DI
		if (hasInterfaceConfig)
		{
			sb.AppendLine($"{indent}\tinternal static {configInterfaceType}? _configOverride;");
			sb.AppendLine();
		}
		var contextFieldName = templated ? "_baseContext" : "Context";
		var contextVisibility = templated ? "private" : "public";

		// Emit helper to get the config instance
		if (hasInterfaceConfig)
		{
			sb.AppendLine($"{indent}\tprivate static {configInterfaceType} _GetConfig() =>");
			sb.AppendLine($"{indent}\t\t_configOverride ?? new global::{reg.ConfigurationClassName}();");
			sb.AppendLine();
		}

		// Emit _configureElasticsearch_* helper references if using interface path
		if (hasInterfaceConfig)
		{
			if (reg.ConfigureAnalysisReference == "_configureElasticsearch_ConfigureAnalysis")
			{
				sb.AppendLine(
					$"{indent}\tprivate static global::Elastic.Mapping.Analysis.AnalysisBuilder _configureElasticsearch_ConfigureAnalysis(global::Elastic.Mapping.Analysis.AnalysisBuilder a) =>"
				);
				sb.AppendLine($"{indent}\t\t_GetConfig().ConfigureAnalysis(a);");
				sb.AppendLine();
			}

			if (reg.IndexSettingsReference == "_configureElasticsearch_IndexSettings")
			{
				sb.AppendLine(
					$"{indent}\tprivate static global::System.Collections.Generic.IReadOnlyDictionary<string, string>? _configureElasticsearch_IndexSettings =>"
				);
				sb.AppendLine($"{indent}\t\t_GetConfig().IndexSettings;");
				sb.AppendLine();
			}
		}

		// Runtime context: Lazy computation of full index JSON and hashes
		// that include ConfigureMappings, ConfigureAnalysis, and IndexSettings
		EmitRuntimeContext(sb, reg, indent + "\t");

		// Context instance
		sb.AppendLine(
			$"{indent}\t/// <summary>{(templated ? "Base context with mappings and settings. Use <see cref=\"CreateContext\"/> to resolve the name template." : "Elasticsearch context metadata.")}</summary>"
		);
		sb.AppendLine($"{indent}\t{contextVisibility} global::Elastic.Mapping.ElasticsearchTypeContext {contextFieldName} {{ get; }} = new(");
		sb.AppendLine($"{indent}\t\t_GetSettingsJson,");
		sb.AppendLine($"{indent}\t\t_GetMappingJson,");
		sb.AppendLine($"{indent}\t\t_GetIndexJson,");
		sb.AppendLine($"{indent}\t\t_runtimeContext.Value.Hash,");
		sb.AppendLine($"{indent}\t\t_runtimeContext.Value.SettingsHash,");
		sb.AppendLine($"{indent}\t\t_runtimeContext.Value.MappingsHash,");
		sb.AppendLine($"{indent}\t\tnew global::Elastic.Mapping.IndexStrategy()");
		EmitIndexStrategyInit(sb, reg, indent + "\t\t");
		sb.AppendLine(",");
		sb.AppendLine($"{indent}\t\tnew global::Elastic.Mapping.SearchStrategy()");
		EmitSearchStrategyInit(sb, reg, indent + "\t\t");
		sb.AppendLine(",");

		sb.AppendLine($"{indent}\t\tglobal::Elastic.Mapping.EntityTarget.{reg.EntityConfig.EntityTarget})");
		sb.AppendLine($"{indent}\t{{");
		sb.AppendLine($"{indent}\t\tDataStreamMode = global::Elastic.Mapping.DataStreamMode.{reg.EntityConfig.DataStreamMode},");
		sb.AppendLine(
			$"{indent}\t\tWiredStreamIngestEndpoint = global::Elastic.Mapping.WiredStreamIngestEndpoint.{reg.EntityConfig.WiredStreamIngestEndpoint},"
		);

		EmitAccessorDelegate(sb, reg.IngestProperties.IdPropertyName, reg.IngestProperties.IdIsNonNullableValueType, typeFqn, "GetId", false, indent + "\t\t");
		EmitAccessorDelegate(
			sb,
			reg.IngestProperties.ContentHashPropertyName,
			reg.IngestProperties.ContentHashIsNonNullableValueType,
			typeFqn,
			"GetContentHash",
			false,
			indent + "\t\t"
		);

		if (reg.IngestProperties.ContentHashFieldName != null)
			sb.AppendLine($"{indent}\t\tContentHashFieldName = \"{reg.IngestProperties.ContentHashFieldName}\",");
		else
			sb.AppendLine($"{indent}\t\tContentHashFieldName = null,");

		EmitTimestampDelegate(sb, reg.IngestProperties.TimestampPropertyName, reg.IngestProperties.TimestampPropertyType, typeFqn, indent + "\t\t");

		// ConfigureAnalysis delegate
		if (reg.ConfigureAnalysisReference != null)
			sb.AppendLine($"{indent}\t\tConfigureAnalysis = {reg.ConfigureAnalysisReference},");
		else
			sb.AppendLine($"{indent}\t\tConfigureAnalysis = null,");

		sb.AppendLine($"{indent}\t\tMappedType = typeof(global::{typeFqn}),");

		// IndexSettings
		if (reg.IndexSettingsReference != null)
			sb.AppendLine($"{indent}\t\tIndexSettings = {reg.IndexSettingsReference},");
		else
			sb.AppendLine($"{indent}\t\tIndexSettings = null,");

		// Batch tracking setters
		EmitBatchTrackingSetterDelegate(
			sb,
			reg.IngestProperties.BatchIndexDatePropertyName,
			reg.IngestProperties.BatchIndexDatePropertyType,
			typeFqn,
			"SetBatchIndexDate",
			indent + "\t\t"
		);
		EmitBatchTrackingSetterDelegate(
			sb,
			reg.IngestProperties.LastUpdatedPropertyName,
			reg.IngestProperties.LastUpdatedPropertyType,
			typeFqn,
			"SetLastUpdated",
			indent + "\t\t"
		);

		if (reg.IngestProperties.BatchIndexDateFieldName != null)
			sb.AppendLine($"{indent}\t\tBatchIndexDateFieldName = \"{reg.IngestProperties.BatchIndexDateFieldName}\",");
		else
			sb.AppendLine($"{indent}\t\tBatchIndexDateFieldName = null,");

		if (reg.IngestProperties.LastUpdatedFieldName != null)
			sb.AppendLine($"{indent}\t\tLastUpdatedFieldName = \"{reg.IngestProperties.LastUpdatedFieldName}\",");
		else
			sb.AppendLine($"{indent}\t\tLastUpdatedFieldName = null,");

		// AI enrichment provider — when IndexVariant is set, only attach to the matching variant
		if (
			model.AiEnrichment != null && model.AiEnrichment.DocumentTypeFullyQualifiedName == reg.TypeFullyQualifiedName &&
			(model.AiEnrichment.IndexVariant == null || model.AiEnrichment.IndexVariant == reg.Variant)
		)
			sb.AppendLine($"{indent}\t\tAiEnrichmentProvider = new {model.AiEnrichment.DocumentTypeName}AiEnrichmentProvider(),");
		else
			sb.AppendLine($"{indent}\t\tAiEnrichmentProvider = null,");

		// MappingVersion from [Index] or [DataStream] attribute
		// MappingVersionFromAssembly takes precedence over MappingVersion
		var useAssemblyVersion = (reg.IndexConfig?.MappingVersionFromAssembly ?? false) || (reg.DataStreamConfig?.MappingVersionFromAssembly ?? false);
		var mappingVersion = reg.IndexConfig?.MappingVersion ?? reg.DataStreamConfig?.MappingVersion;
		if (useAssemblyVersion)
			sb.AppendLine($"{indent}\t\tMappingVersion = typeof({model.ContextTypeName}).Assembly.GetName().Version?.ToString(),");
		else if (mappingVersion != null)
			sb.AppendLine($"{indent}\t\tMappingVersion = \"{mappingVersion}\",");
		else
			sb.AppendLine($"{indent}\t\tMappingVersion = null,");

		sb.AppendLine($"{indent}\t\tAiIndex = {(reg.AiIndex ? "true" : "false")},");

		sb.AppendLine($"{indent}\t}};");
		sb.AppendLine();

		if (templated)
		{
			sb.AppendLine($"{indent}\t/// <summary>");
			sb.AppendLine($"{indent}\t/// Exposes the base context (without a resolved index name) so this resolver");
			sb.AppendLine($"{indent}\t/// satisfies <see cref=\"global::Elastic.Mapping.IStaticMappingResolver{{T}}\"/>.");
			sb.AppendLine($"{indent}\t/// For a fully resolved context with concrete index name, call <see cref=\"CreateContext\"/>.");
			sb.AppendLine($"{indent}\t/// </summary>");
			sb.AppendLine($"{indent}\tpublic global::Elastic.Mapping.ElasticsearchTypeContext Context => _baseContext;");
			sb.AppendLine();
		}

		// Hash accessors — delegate to runtime-computed values that include all overrides
		sb.AppendLine(
			$"{indent}\t/// <summary>Combined hash of settings and mappings (includes ConfigureMappings, ConfigureAnalysis, IndexSettings).</summary>"
		);
		sb.AppendLine($"{indent}\tpublic string Hash => _runtimeContext.Value.Hash;");
		sb.AppendLine();
		sb.AppendLine($"{indent}\t/// <summary>Hash of full settings JSON (includes ConfigureAnalysis, IndexSettings).</summary>");
		sb.AppendLine($"{indent}\tpublic string SettingsHash => _runtimeContext.Value.SettingsHash;");
		sb.AppendLine();
		sb.AppendLine($"{indent}\t/// <summary>Hash of mappings JSON (includes ConfigureMappings).</summary>");
		sb.AppendLine($"{indent}\tpublic string MappingsHash => _runtimeContext.Value.MappingsHash;");
		sb.AppendLine();

		// Strategies
		EmitIndexStrategy(sb, reg, indent + "\t");
		EmitSearchStrategy(sb, reg, indent + "\t");

		// JSON methods
		EmitJsonMethods(sb, settingsJson, mappingsJson, indexJson, reg, indent + "\t");

		// Fields, FieldMapping, IgnoredProperties, GetPropertyMap
		SharedEmitterHelpers.EmitFieldsClass(sb, typeModel, indent + "\t");
		SharedEmitterHelpers.EmitFieldMappingClass(sb, typeModel, indent + "\t");
		SharedEmitterHelpers.EmitIgnoredProperties(sb, typeModel, indent + "\t");
		SharedEmitterHelpers.EmitGetPropertyMap(sb, typeModel, typeFqn, indent + "\t");
		SharedEmitterHelpers.EmitTextFieldsSet(sb, typeModel, indent + "\t");

		// GetTypeFieldMetadata method
		sb.AppendLine();
		sb.AppendLine($"{indent}\t/// <summary>Gets type field metadata for this resolver.</summary>");
		sb.AppendLine($"{indent}\tpublic global::Elastic.Mapping.TypeFieldMetadata GetTypeFieldMetadata() => new(");
		sb.AppendLine($"{indent}\t\tFieldMapping.PropertyToField,");
		sb.AppendLine($"{indent}\t\tIgnoredProperties,");
		sb.AppendLine($"{indent}\t\tGetPropertyMap)");
		sb.AppendLine($"{indent}\t{{");
		sb.AppendLine($"{indent}\t\tTextFields = TextFields");
		sb.AppendLine($"{indent}\t}};");

		// IStaticMappingResolver<T> members
		EmitBatchTrackingMembers(sb, reg, typeFqn, indent + "\t");

		// CreateContext method for templated names
		if (IsTemplated(reg))
			EmitCreateContextMethod(sb, reg, indent + "\t");

		sb.AppendLine($"{indent}}}");
	}

	private static void EmitCreateContextMethod(StringBuilder sb, TypeRegistration reg, string indent)
	{
		var template = reg.IndexConfig!.NameTemplate!;
		var placeholders = ParseTemplatePlaceholders(template);

		// Build parameter list: required params first, well-known optional params last
		var parameters = new List<string>();
		foreach (var p in placeholders)
		{
			var paramName = p.Name;
			// Escape C# keywords
			if (paramName is "namespace" or "environment")
				paramName = "@" + paramName;

			parameters.Add(p.IsWellKnown ? $"string? {paramName} = null" : $"string {paramName}");
		}

		sb.AppendLine();
		sb.AppendLine($"{indent}/// <summary>");
		sb.AppendLine($"{indent}/// Resolves the name template <c>\"{template}\"</c> and returns a concrete");
		sb.AppendLine($"{indent}/// <see cref=\"global::Elastic.Mapping.ElasticsearchTypeContext\"/>.");
		sb.AppendLine($"{indent}/// </summary>");
		sb.AppendLine($"{indent}public global::Elastic.Mapping.ElasticsearchTypeContext CreateContext({string.Join(", ", parameters)})");
		sb.AppendLine($"{indent}{{");

		// Resolve well-known placeholders
		foreach (var p in placeholders.Where(p => p.IsWellKnown))
		{
			var paramName = p.Name is "namespace" or "environment" ? "@" + p.Name : p.Name;
			sb.AppendLine($"{indent}\t{paramName} ??= global::Elastic.Mapping.ElasticsearchTypeContext.ResolveDefaultNamespace();");
		}

		// Build the interpolated string
		var interpolated = template;
		foreach (var p in placeholders)
		{
			var paramName = p.Name is "namespace" or "environment" ? "@" + p.Name : p.Name;
			interpolated = interpolated.Replace($"{{{p.Name}}}", $"{{{paramName}}}");
		}

		sb.AppendLine($"{indent}\tvar name = $\"{interpolated}\".ToLowerInvariant();");

		// Build the new context with resolved name
		var datePattern = reg.IndexConfig.DatePattern;
		var readAlias = reg.IndexConfig.ReadAlias;

		sb.AppendLine($"{indent}\treturn _baseContext with");
		sb.AppendLine($"{indent}\t{{");
		sb.AppendLine($"{indent}\t\tIndexStrategy = new global::Elastic.Mapping.IndexStrategy");
		sb.AppendLine($"{indent}\t\t{{");
		sb.AppendLine($"{indent}\t\t\tWriteTarget = name,");
		if (!string.IsNullOrEmpty(datePattern))
			sb.AppendLine($"{indent}\t\t\tDatePattern = \"{datePattern}\",");
		sb.AppendLine($"{indent}\t\t}},");
		sb.AppendLine($"{indent}\t\tSearchStrategy = new global::Elastic.Mapping.SearchStrategy");
		sb.AppendLine($"{indent}\t\t{{");
		if (!string.IsNullOrEmpty(readAlias))
			sb.AppendLine($"{indent}\t\t\tReadAlias = \"{readAlias}\",");
		if (!string.IsNullOrEmpty(datePattern))
			sb.AppendLine($"{indent}\t\t\tPattern = name + \"-*\",");
		sb.AppendLine($"{indent}\t\t}},");
		sb.AppendLine($"{indent}\t}};");
		sb.AppendLine($"{indent}}}");
	}

	private static void EmitRuntimeContext(StringBuilder sb, TypeRegistration reg, string indent)
	{
		var analysisRef = reg.ConfigureAnalysisReference;
		var indexSettingsRef = reg.IndexSettingsReference;

		// Build the expression for the ConfigureAnalysis parameter
		string analysisExpr;
		if (analysisRef != null)
			analysisExpr =
				$"(global::System.Func<global::Elastic.Mapping.Analysis.AnalysisBuilder, global::Elastic.Mapping.Analysis.AnalysisBuilder>){analysisRef}";
		else
			analysisExpr = "null";

		// Build the expression for the IndexSettings parameter
		var indexSettingsExpr = indexSettingsRef ?? "null";

		sb.AppendLine(
			$"{indent}private static readonly global::System.Lazy<(string IndexJson, string Hash, string SettingsHash, string MappingsHash)> _runtimeContext = new(static () =>"
		);
		sb.AppendLine($"{indent}{{");
		sb.AppendLine($"{indent}\tvar fullSettings = global::Elastic.Mapping.ElasticsearchTypeContext.BuildFullSettingsJson(");
		sb.AppendLine($"{indent}\t\t_GetSettingsJson(), {analysisExpr}, {indexSettingsExpr});");
		sb.AppendLine($"{indent}\tvar mappings = _GetMappingJson();");
		sb.AppendLine($"{indent}\tvar indexJson = \"{{\\\"settings\\\":\" + fullSettings + \",\\\"mappings\\\":\" + mappings + \"}}\";");
		sb.AppendLine($"{indent}\treturn (");
		sb.AppendLine($"{indent}\t\tindexJson,");
		sb.AppendLine($"{indent}\t\tglobal::Elastic.Mapping.ElasticsearchTypeContext.ComputeHash(indexJson),");
		sb.AppendLine($"{indent}\t\tglobal::Elastic.Mapping.ElasticsearchTypeContext.ComputeHash(fullSettings),");
		sb.AppendLine($"{indent}\t\tglobal::Elastic.Mapping.ElasticsearchTypeContext.ComputeHash(mappings));");
		sb.AppendLine($"{indent}}});");
		sb.AppendLine();
	}

	/// <summary>A DateTime property takes the UTC time of the stamp: a DateTimeOffset converts to it only explicitly.</summary>
	private static string StampValue(string? propertyType) => propertyType is "System.DateTime" or "System.DateTime?" ? "val.UtcDateTime" : "val";

	private static void EmitBatchTrackingMembers(StringBuilder sb, TypeRegistration reg, string typeFqn, string indent)
	{
		var ingest = reg.IngestProperties;
		sb.AppendLine();

		if (ingest.BatchIndexDatePropertyName != null)
		{
			sb.AppendLine($"{indent}/// <inheritdoc />");
			sb.AppendLine($"{indent}public global::System.Action<global::{typeFqn}, global::System.DateTimeOffset>? SetBatchIndexDate {{ get; }} =");
			sb.AppendLine($"{indent}\tstatic (obj, val) => obj.{ingest.BatchIndexDatePropertyName} = {StampValue(ingest.BatchIndexDatePropertyType)};");
		}
		else
		{
			sb.AppendLine($"{indent}/// <inheritdoc />");
			sb.AppendLine($"{indent}public global::System.Action<global::{typeFqn}, global::System.DateTimeOffset>? SetBatchIndexDate => null;");
		}
		sb.AppendLine();

		if (ingest.LastUpdatedPropertyName != null)
		{
			sb.AppendLine($"{indent}/// <inheritdoc />");
			sb.AppendLine($"{indent}public global::System.Action<global::{typeFqn}, global::System.DateTimeOffset>? SetLastUpdated {{ get; }} =");
			sb.AppendLine($"{indent}\tstatic (obj, val) => obj.{ingest.LastUpdatedPropertyName} = {StampValue(ingest.LastUpdatedPropertyType)};");
		}
		else
		{
			sb.AppendLine($"{indent}/// <inheritdoc />");
			sb.AppendLine($"{indent}public global::System.Action<global::{typeFqn}, global::System.DateTimeOffset>? SetLastUpdated => null;");
		}
		sb.AppendLine();

		if (ingest.BatchIndexDateFieldName != null)
			sb.AppendLine($"{indent}/// <inheritdoc />\n{indent}public string? BatchIndexDateFieldName => \"{ingest.BatchIndexDateFieldName}\";");
		else
			sb.AppendLine($"{indent}/// <inheritdoc />\n{indent}public string? BatchIndexDateFieldName => null;");
		sb.AppendLine();

		if (ingest.LastUpdatedFieldName != null)
			sb.AppendLine($"{indent}/// <inheritdoc />\n{indent}public string? LastUpdatedFieldName => \"{ingest.LastUpdatedFieldName}\";");
		else
			sb.AppendLine($"{indent}/// <inheritdoc />\n{indent}public string? LastUpdatedFieldName => null;");
	}

	private static void EmitBatchTrackingSetterDelegate(
		StringBuilder sb,
		string? propertyName,
		string? propertyType,
		string typeFqn,
		string paramName,
		string indent
	)
	{
		if (propertyName != null)
		{
			sb.AppendLine($"{indent}{paramName} = static (obj, val) => ((global::{typeFqn})obj).{propertyName} = {StampValue(propertyType)},");
		}
		else
			sb.AppendLine($"{indent}{paramName} = null,");
	}

	private static void EmitAccessorDelegate(
		StringBuilder sb,
		string? propertyName,
		bool isNonNullableValueType,
		string typeFqn,
		string paramName,
		bool isLast,
		string indent
	)
	{
		if (propertyName != null)
		{
			var comma = isLast ? "" : ",";
			// ?. does not compile on an int or a Guid; their text must not depend on the culture of the process
			var read = isNonNullableValueType
				? $"global::System.Convert.ToString(((global::{typeFqn})obj).{propertyName}, global::System.Globalization.CultureInfo.InvariantCulture)"
				: $"((global::{typeFqn})obj).{propertyName}?.ToString()";
			sb.AppendLine($"{indent}{paramName} = static (obj) => {read}{comma}");
		}
		else
		{
			var comma = isLast ? "" : ",";
			sb.AppendLine($"{indent}{paramName} = null{comma}");
		}
	}

	private static void EmitTimestampDelegate(StringBuilder sb, string? propertyName, string? propertyType, string typeFqn, string indent)
	{
		if (propertyName != null && propertyType != null)
		{
			if (propertyType == "System.DateTimeOffset" || propertyType == "System.DateTimeOffset?")
			{
				sb.AppendLine($"{indent}GetTimestamp = static (obj) => ((global::{typeFqn})obj).{propertyName},");
			}
			else if (propertyType == "System.DateTime")
			{
				sb.AppendLine(
					$"{indent}GetTimestamp = static (obj) => {{ var v = ((global::{typeFqn})obj).{propertyName}; return new global::System.DateTimeOffset(v); }},"
				);
			}
			else if (propertyType == "System.DateTime?")
			{
				sb.AppendLine(
					$"{indent}GetTimestamp = static (obj) => {{ var v = ((global::{typeFqn})obj).{propertyName}; return v.HasValue ? new global::System.DateTimeOffset(v.Value) : (global::System.DateTimeOffset?)null; }},"
				);
			}
			else
			{
				sb.AppendLine($"{indent}GetTimestamp = null,");
			}
		}
		else
		{
			sb.AppendLine($"{indent}GetTimestamp = null,");
		}
	}

	private static void EmitMappingContextClass(StringBuilder sb, ContextMappingModel model, string indent)
	{
		sb.AppendLine($"{indent}private sealed class _MappingContext : global::Elastic.Mapping.IElasticsearchMappingContext");
		sb.AppendLine($"{indent}{{");
		sb.AppendLine(
			$"{indent}\tpublic global::System.Collections.Generic.IReadOnlyDictionary<global::System.Type, global::Elastic.Mapping.TypeFieldMetadata> All => {model.ContextTypeName}.All;"
		);
		sb.AppendLine($"{indent}}}");
	}

	private static void EmitIndexStrategy(StringBuilder sb, TypeRegistration reg, string indent)
	{
		sb.AppendLine($"{indent}/// <summary>Write target configuration.</summary>");
		sb.AppendLine($"{indent}public global::Elastic.Mapping.IndexStrategy IndexStrategy => new()");
		sb.AppendLine($"{indent}{{");

		if (reg.DataStreamConfig != null)
			EmitDataStreamProperties(sb, reg.DataStreamConfig, indent);
		else if (reg.IndexConfig != null)
			EmitIndexProperties(sb, reg.IndexConfig, indent);

		sb.AppendLine($"{indent}}};");
		sb.AppendLine();
	}

	private static void EmitSearchStrategy(StringBuilder sb, TypeRegistration reg, string indent)
	{
		sb.AppendLine($"{indent}/// <summary>Search target configuration.</summary>");
		sb.AppendLine($"{indent}public global::Elastic.Mapping.SearchStrategy SearchStrategy => new()");
		sb.AppendLine($"{indent}{{");

		if (reg.DataStreamConfig != null)
			sb.AppendLine($"{indent}\tPattern = \"{reg.DataStreamConfig.SearchPattern}\",");
		else if (reg.IndexConfig != null)
			EmitSearchProperties(sb, reg.IndexConfig, indent);

		sb.AppendLine($"{indent}}};");
		sb.AppendLine();
	}

	private static void EmitIndexStrategyInit(StringBuilder sb, TypeRegistration reg, string indent)
	{
		sb.AppendLine($"{indent}{{");

		if (reg.DataStreamConfig != null)
			EmitDataStreamProperties(sb, reg.DataStreamConfig, indent);
		else if (reg.IndexConfig != null)
			EmitIndexProperties(sb, reg.IndexConfig, indent);

		sb.Append($"{indent}}}");
	}

	private static void EmitSearchStrategyInit(StringBuilder sb, TypeRegistration reg, string indent)
	{
		sb.AppendLine($"{indent}{{");

		if (reg.DataStreamConfig != null)
			sb.AppendLine($"{indent}\tPattern = \"{reg.DataStreamConfig.SearchPattern}\",");
		else if (reg.IndexConfig != null)
			EmitSearchProperties(sb, reg.IndexConfig, indent);

		sb.Append($"{indent}}}");
	}

	private static void EmitDataStreamProperties(StringBuilder sb, DataStreamConfigModel ds, string indent)
	{
		if (ds.FullName != null)
			sb.AppendLine($"{indent}\tDataStreamName = \"{ds.FullName}\",");

		sb.AppendLine($"{indent}\tType = \"{ds.Type}\",");
		sb.AppendLine($"{indent}\tDataset = \"{ds.Dataset}\",");

		if (ds.Namespace != null)
			sb.AppendLine($"{indent}\tNamespace = \"{ds.Namespace}\",");
	}

	private static void EmitIndexProperties(StringBuilder sb, IndexConfigModel idx, string indent)
	{
		if (!string.IsNullOrEmpty(idx.WriteAlias))
			sb.AppendLine($"{indent}\tWriteTarget = \"{idx.WriteAlias}\",");
		else if (!string.IsNullOrEmpty(idx.Name))
			sb.AppendLine($"{indent}\tWriteTarget = \"{idx.Name}\",");

		if (!string.IsNullOrEmpty(idx.DatePattern))
			sb.AppendLine($"{indent}\tDatePattern = \"{idx.DatePattern}\",");
	}

	private static void EmitSearchProperties(StringBuilder sb, IndexConfigModel idx, string indent)
	{
		// Auto-derive search pattern from write target and date pattern
		var writeTarget = idx.WriteAlias ?? idx.Name;
		if (!string.IsNullOrEmpty(writeTarget) && !string.IsNullOrEmpty(idx.DatePattern))
			sb.AppendLine($"{indent}\tPattern = \"{writeTarget}-*\",");

		if (!string.IsNullOrEmpty(idx.ReadAlias))
			sb.AppendLine($"{indent}\tReadAlias = \"{idx.ReadAlias}\",");
	}

	private static void EmitJsonMethods(StringBuilder sb, string settingsJson, string mappingsJson, string indexJson, TypeRegistration reg, string indent)
	{
		var typeFqn = reg.TypeFullyQualifiedName;
		var builderType = $"{MappingsBuilderFqn}<global::{typeFqn}>";
		var hasInterfaceConfig = reg.ConfigurationClassName != null;

		// Static backing for settings
		sb.AppendLine($"{indent}private static string _GetSettingsJson() =>");
		SharedEmitterHelpers.EmitRawStringLiteral(sb, settingsJson, indent + "\t");
		sb.AppendLine();

		if (reg.HasConfigureMappings)
		{
			sb.AppendLine($"{indent}private static string _GetBaseMappingJson() =>");
			SharedEmitterHelpers.EmitRawStringLiteral(sb, mappingsJson, indent + "\t");
			sb.AppendLine();

			sb.AppendLine($"{indent}private static readonly global::System.Lazy<string> _mergedMappingJson = new(static () => _ApplyMappingOverrides());");
			sb.AppendLine();
			sb.AppendLine($"{indent}private static string _ApplyMappingOverrides()");
			sb.AppendLine($"{indent}{{");

			if (reg.ContextConfigureMappingsReference != null)
			{
				// Context-level static method takes priority
				sb.AppendLine($"{indent}\tvar builder = {reg.ContextConfigureMappingsReference}(new {builderType}());");
			}
			else if (hasInterfaceConfig)
			{
				// IConfigureElasticsearch<T> interface path (config class or entity type)
				sb.AppendLine($"{indent}\tvar builder = _GetConfig().ConfigureMappings(new {builderType}());");
			}
			else
			{
				sb.AppendLine($"{indent}\tvar builder = new {builderType}();");
			}

			if (reg.AiIndex)
				sb.AppendLine($"{indent}\treturn global::Elastic.Mapping.AiIndexMapping.MergeInto(builder.Build().MergeIntoMappings(_GetBaseMappingJson()));");
			else
				sb.AppendLine($"{indent}\treturn builder.Build().MergeIntoMappings(_GetBaseMappingJson());");
			sb.AppendLine($"{indent}}}");
			sb.AppendLine();
			sb.AppendLine($"{indent}private static string _GetMappingJson() => _mergedMappingJson.Value;");
		}
		else if (reg.AiIndex)
		{
			sb.AppendLine($"{indent}private static string _GetBaseMappingJson() =>");
			SharedEmitterHelpers.EmitRawStringLiteral(sb, mappingsJson, indent + "\t");
			sb.AppendLine();
			sb.AppendLine($"{indent}private static readonly global::System.Lazy<string> _mergedMappingJson = new(static () =>");
			sb.AppendLine($"{indent}\tglobal::Elastic.Mapping.AiIndexMapping.MergeInto(_GetBaseMappingJson()));");
			sb.AppendLine();
			sb.AppendLine($"{indent}private static string _GetMappingJson() => _mergedMappingJson.Value;");
		}
		else
		{
			sb.AppendLine($"{indent}private static string _GetMappingJson() =>");
			SharedEmitterHelpers.EmitRawStringLiteral(sb, mappingsJson, indent + "\t");
		}
		sb.AppendLine();

		sb.AppendLine($"{indent}private static string _GetIndexJson() => _runtimeContext.Value.IndexJson;");
		sb.AppendLine();

		sb.AppendLine($"{indent}/// <summary>Returns the index settings JSON.</summary>");
		sb.AppendLine($"{indent}public string GetSettingsJson() => _GetSettingsJson();");
		sb.AppendLine();
		sb.AppendLine($"{indent}/// <summary>Returns the mappings JSON.</summary>");
		sb.AppendLine($"{indent}public string GetMappingJson() => _GetMappingJson();");
		sb.AppendLine();
		sb.AppendLine($"{indent}/// <summary>Returns the complete index JSON (settings + mappings).</summary>");
		sb.AppendLine($"{indent}public string GetIndexJson() => _GetIndexJson();");
	}
}
