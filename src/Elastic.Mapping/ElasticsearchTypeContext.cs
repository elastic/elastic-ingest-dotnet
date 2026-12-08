// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Mapping.Analysis;

namespace Elastic.Mapping;

/// <summary>
/// Type-specific context containing all Elasticsearch metadata generated at compile time.
/// Provides centralized resolve methods for index names, aliases, and search patterns.
/// </summary>
/// <remarks>
/// The generator in your assembly creates this type, so it stays public. The nine parameters of the constructor are what every
/// context has; everything else is an <c>init</c> property with a default, so a later release can add one without breaking code
/// that an earlier generator produced. Use <c>with</c> or an object initializer, not a longer constructor.
/// </remarks>
/// <param name="GetSettingsJson">Function that returns the index settings JSON.</param>
/// <param name="GetMappingsJson">Function that returns the mappings JSON.</param>
/// <param name="GetIndexJson">Function that returns the complete index JSON (settings + mappings).</param>
/// <param name="Hash">Combined hash of settings and mappings for change detection.</param>
/// <param name="SettingsHash">Hash of settings JSON only.</param>
/// <param name="MappingsHash">Hash of mappings JSON only.</param>
/// <param name="IndexStrategy">Write target configuration (alias, data stream name, date pattern).</param>
/// <param name="SearchStrategy">Search target configuration (pattern, read alias).</param>
/// <param name="EntityTarget">The Elasticsearch target type (Index, DataStream, WiredStream).</param>
public record ElasticsearchTypeContext(
	Func<string> GetSettingsJson,
	Func<string> GetMappingsJson,
	Func<string> GetIndexJson,
	string Hash,
	string SettingsHash,
	string MappingsHash,
	IndexStrategy? IndexStrategy,
	SearchStrategy? SearchStrategy,
	EntityTarget EntityTarget
)
{
	/// <summary>Data stream mode for specialized types (Default, LogsDb, Tsdb).</summary>
	public DataStreamMode DataStreamMode { get; init; } = DataStreamMode.Default;

	/// <summary>Bulk path prefix for wired streams (<c>logs</c>, <c>logs.ecs</c>, <c>logs.otel</c>).</summary>
	public WiredStreamIngestEndpoint WiredStreamIngestEndpoint { get; init; } = WiredStreamIngestEndpoint.Logs;

	/// <summary>Generated accessor delegate for the [Id] property. Returns document _id.</summary>
	public Func<object, string?>? GetId { get; init; }

	/// <summary>Generated accessor delegate for the [ContentHash] property. Returns content hash for upserts.</summary>
	public Func<object, string?>? GetContentHash { get; init; }

	/// <summary>The JSON field name of the [ContentHash] property (resolved from [JsonPropertyName] or naming policy).</summary>
	public string? ContentHashFieldName { get; init; }

	/// <summary>Generated accessor delegate for the [Timestamp] property. Returns timestamp for data streams/date patterns.</summary>
	public Func<object, DateTimeOffset?>? GetTimestamp { get; init; }

	/// <summary>Optional delegate for configuring analysis settings at runtime.</summary>
	public Func<AnalysisBuilder, AnalysisBuilder>? ConfigureAnalysis { get; init; }

	/// <summary>The CLR type this context maps.</summary>
	public Type? MappedType { get; init; }

	/// <summary>
	/// Additional index settings (for example <c>index.default_pipeline</c>) written to the settings component template, from
	/// the <c>IndexSettings</c> of <c>IConfigureElasticsearch&lt;TDocument&gt;</c> (net8.0 and later; not a cref because the interface does not exist on netstandard2.0). A setting here replaces one of the same name that the bootstrap
	/// sets itself, such as <c>index.lifecycle.name</c>.
	/// </summary>
	public IReadOnlyDictionary<string, string>? IndexSettings { get; init; }

	/// <summary>
	/// When true, the index pattern uses a single fixed batch date (captured at channel creation)
	/// instead of per-document timestamps. All documents in a batch are written to the same concrete index.
	/// </summary>
	public bool IndexPatternUseBatchDate { get; init; }

	/// <summary>Generated setter delegate for the [BatchIndexDate] property. Stamps each document with the batch date.</summary>
	public Action<object, DateTimeOffset>? SetBatchIndexDate { get; init; }

	/// <summary>Generated setter delegate for the [LastUpdated] property. Stamps each document with the current time.</summary>
	public Action<object, DateTimeOffset>? SetLastUpdated { get; init; }

	/// <summary>The JSON field name of the [BatchIndexDate] property.</summary>
	public string? BatchIndexDateFieldName { get; init; }

	/// <summary>The JSON field name of the [LastUpdated] property.</summary>
	public string? LastUpdatedFieldName { get; init; }

	/// <summary>Source-generated AI enrichment provider for this document type, if any.</summary>
	public IAiEnrichmentProvider? AiEnrichmentProvider { get; init; }

	/// <summary>Optional mapping version for version-aware bootstrap guards.</summary>
	public string? MappingVersion { get; init; }

	/// <summary>
	/// When true, the mappings include the <see cref="Mapping.AiIndexMapping"/> base fields and the index
	/// template composes the <c>ai-index@mappings</c> component template.
	/// </summary>
	public bool AiIndex { get; init; }

	// ── Resolve methods ──────────────────────────────────────────────────

	/// <summary>
	/// Resolves the concrete index name for a given timestamp.
	/// <para>
	/// When <see cref="Mapping.IndexStrategy.DatePattern"/> is configured, produces a
	/// timestamped name such as <c>"my-index-2026.02.24.120000"</c>.
	/// Otherwise returns the write target as-is.
	/// </para>
	/// </summary>
	public string ResolveIndexName(DateTimeOffset timestamp)
	{
		var wt = IndexStrategy?.WriteTarget ?? throw new InvalidOperationException("No write target configured");
		return (IndexStrategy?.DatePattern is { } pattern ? $"{wt}-{timestamp.ToString(pattern, CultureInfo.InvariantCulture)}" : wt).ToLowerInvariant();
	}

	/// <summary>
	/// Builds a <see cref="string.Format(string, object[])"/>-compatible index name pattern for bulk operations.
	/// <para>
	/// When <paramref name="batchTimestamp"/> is provided and a date pattern is set,
	/// returns a precomputed concrete name. When only a date pattern is set, returns a
	/// format string like <c>"my-index-{0:yyyy.MM.dd}"</c>.
	/// Otherwise returns the fixed write target.
	/// </para>
	/// </summary>
	public string ResolveIndexFormat(DateTimeOffset? batchTimestamp = null)
	{
		var wt = (IndexStrategy?.WriteTarget ?? throw new InvalidOperationException("No write target configured")).ToLowerInvariant();
		if (IndexStrategy?.DatePattern is { } pattern)
		{
			return batchTimestamp is { } ts ? $"{wt}-{ts.ToString(pattern, CultureInfo.InvariantCulture)}" : $"{wt}-{{0:{pattern}}}";
		}
		return wt;
	}

	/// <summary>
	/// Resolves the write alias name.
	/// <para>
	/// When <see cref="Mapping.IndexStrategy.DatePattern"/> is set, returns
	/// <c>"{writeTarget}-latest"</c>. Otherwise returns the write target directly.
	/// </para>
	/// </summary>
	public string ResolveWriteAlias()
	{
		var wt = (IndexStrategy?.WriteTarget ?? throw new InvalidOperationException("No write target configured")).ToLowerInvariant();
		return IndexStrategy?.DatePattern != null ? $"{wt}-latest" : wt;
	}

	/// <summary>
	/// Resolves the best read target: <see cref="Mapping.SearchStrategy.ReadAlias"/>
	/// if available, otherwise falls back to <see cref="ResolveWriteAlias"/>.
	/// </summary>
	public string ResolveReadTarget()
	{
		var readAlias = SearchStrategy?.ReadAlias;
		return !string.IsNullOrEmpty(readAlias) ? readAlias!.ToLowerInvariant() : ResolveWriteAlias();
	}

	/// <summary>
	/// Resolves the wildcard search pattern for index templates and search operations.
	/// <para>
	/// Date-rolling indices: <c>"{writeTarget}-*"</c>.
	/// Fixed-name indices: <c>"{writeTarget}*"</c>.
	/// Data streams: <c>"{type}-{dataset}-*"</c>.
	/// </para>
	/// </summary>
	public string ResolveSearchPattern() =>
		(EntityTarget switch
		{
			EntityTarget.DataStream or EntityTarget.WiredStream when IndexStrategy?.Type != null && IndexStrategy?.Dataset != null =>
				$"{IndexStrategy.Type}-{IndexStrategy.Dataset}-*",
			EntityTarget.Index when IndexStrategy is { WriteTarget: { } wt, DatePattern: not null } => $"{wt}-*",
			EntityTarget.Index when IndexStrategy?.WriteTarget != null => $"{IndexStrategy.WriteTarget}*",
			_ =>
				MappedType is { } type
					? type.Name.ToLowerInvariant() + "-*"
					: throw new InvalidOperationException("Cannot resolve search pattern from context: it has no index strategy and no mapped type.")
		}).ToLowerInvariant();

	/// <summary>
	/// Resolves the format string for alias operations.
	/// <para>
	/// When <see cref="Mapping.IndexStrategy.DatePattern"/> is set, returns
	/// <c>"{writeTarget}-{0}"</c> for use with <see cref="string.Format(string,object)"/>.
	/// Otherwise returns the fixed write target.
	/// </para>
	/// </summary>
	public string ResolveAliasFormat()
	{
		var wt = (IndexStrategy?.WriteTarget ?? throw new InvalidOperationException("No write target configured")).ToLowerInvariant();
		return IndexStrategy?.DatePattern != null ? $"{wt}-{{0}}" : wt;
	}

	/// <summary>
	/// Resolves the effective data stream name.
	/// <para>
	/// When <see cref="Mapping.IndexStrategy.DataStreamName"/> is null (namespace omitted),
	/// falls back to <c>{Type}-{Dataset}-{ResolveDefaultNamespace()}</c>.
	/// </para>
	/// </summary>
	public string ResolveDataStreamName()
	{
		if (IndexStrategy?.DataStreamName != null)
			return IndexStrategy.DataStreamName.ToLowerInvariant();

		if (IndexStrategy?.Type != null && IndexStrategy?.Dataset != null)
		{
			var ns = IndexStrategy.Namespace ?? ResolveDefaultNamespace();
			return $"{IndexStrategy.Type}-{IndexStrategy.Dataset}-{ns}".ToLowerInvariant();
		}

		throw new InvalidOperationException("DataStream targets require either DataStreamName or Type+Dataset on IndexStrategy.");
	}

	/// <summary>
	/// Resolves the component/index template name.
	/// </summary>
	public string ResolveTemplateName() =>
		(EntityTarget switch
		{
			EntityTarget.DataStream or EntityTarget.WiredStream when IndexStrategy?.Type != null && IndexStrategy?.Dataset != null =>
				$"{IndexStrategy.Type}-{IndexStrategy.Dataset}",
			EntityTarget.Index when IndexStrategy?.WriteTarget != null => $"{IndexStrategy.WriteTarget}-template",
			_ =>
				MappedType is { } type
					? type.Name.ToLowerInvariant() + "-template"
					: throw new InvalidOperationException("Cannot resolve template name from context: it has no index strategy and no mapped type.")
		}).ToLowerInvariant();

	/// <summary>
	/// Resolves the wired stream bulk URL path prefix (<c>logs</c>, <c>logs.ecs</c>, or <c>logs.otel</c>).
	/// </summary>
	public string ResolveWiredStreamBulkPathPrefix() => WiredStreamIngestEndpoint.ToBulkPathPrefix();

	// ── With* methods ────────────────────────────────────────────────────

	/// <summary>
	/// Returns a copy of this context with the data stream namespace replaced.
	/// </summary>
	public ElasticsearchTypeContext WithNamespace(string ns) =>
		this with
		{
			IndexStrategy = IndexStrategy == null
				? null
				: new IndexStrategy
				{
					DataStreamName = (IndexStrategy.Type != null && IndexStrategy.Dataset != null
						? $"{IndexStrategy.Type}-{IndexStrategy.Dataset}-{ns}"
						: IndexStrategy.DataStreamName)?.ToLowerInvariant(),
					Type = IndexStrategy.Type?.ToLowerInvariant(),
					Dataset = IndexStrategy.Dataset?.ToLowerInvariant(),
					Namespace = ns.ToLowerInvariant(),
					WriteTarget = IndexStrategy.WriteTarget?.ToLowerInvariant(),
					DatePattern = IndexStrategy.DatePattern,
				},
			SearchStrategy = SearchStrategy == null
				? null
				: new SearchStrategy
				{
					Pattern = SearchStrategy.Pattern?.ToLowerInvariant(),
					ReadAlias = SearchStrategy.ReadAlias?.ToLowerInvariant(),
				}
		};

	/// <summary>
	/// Returns a copy of this context with the index write target replaced.
	/// Search pattern is auto-derived based on the presence of <see cref="Mapping.IndexStrategy.DatePattern"/>:
	/// an explicit <see cref="Mapping.SearchStrategy.Pattern"/> is replaced because it named the old index.
	/// <see cref="ResolveSearchPattern"/> derives its result from the write target either way.
	/// </summary>
	public ElasticsearchTypeContext WithIndexName(string writeTarget) =>
		this with
		{
			IndexStrategy = IndexStrategy == null
				? null
				: new IndexStrategy
				{
					WriteTarget = writeTarget.ToLowerInvariant(),
					DatePattern = IndexStrategy.DatePattern,
					DataStreamName = IndexStrategy.DataStreamName?.ToLowerInvariant(),
					Type = IndexStrategy.Type?.ToLowerInvariant(),
					Dataset = IndexStrategy.Dataset?.ToLowerInvariant(),
					Namespace = IndexStrategy.Namespace?.ToLowerInvariant(),
				},
			SearchStrategy = new SearchStrategy
			{
				ReadAlias = SearchStrategy?.ReadAlias?.ToLowerInvariant(),
				Pattern = IndexStrategy?.DatePattern != null ? $"{writeTarget.ToLowerInvariant()}-*" : null,
			}
		};

	/// <summary>
	/// Returns a copy of this context with the namespace resolved from environment variables.
	/// </summary>
	public ElasticsearchTypeContext WithEnvironmentNamespace() => WithNamespace(ResolveDefaultNamespace());

	// ── Static helpers ───────────────────────────────────────────────────

	/// <summary>
	/// The fallback namespace used when no environment variable is set.
	/// Defaults to <c>"dev"</c>. Set this to override the fallback for all
	/// subsequent calls to <see cref="ResolveDefaultNamespace"/>. It is process-wide and not synchronized:
	/// set it once at startup, before any context resolves a namespace.
	/// </summary>
	public static string DefaultNamespaceFallback { get; set; } = "dev";

	/// <summary>
	/// Resolves the default namespace from environment variables in priority order:
	/// <c>DOTNET_ENVIRONMENT</c> &gt; <c>ASPNETCORE_ENVIRONMENT</c> &gt; <c>ENVIRONMENT</c>,
	/// falling back to <see cref="DefaultNamespaceFallback"/>.
	/// </summary>
	public static string ResolveDefaultNamespace()
	{
		foreach (var name in NamespaceVariables)
		{
			// a variable that is set but empty is as good as unset: an empty namespace would produce the data stream "logs-app-"
			if (Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value))
				return value;
		}

		return DefaultNamespaceFallback;
	}

	private static readonly string[] NamespaceVariables =
	[
		"DOTNET_ENVIRONMENT",
		"ASPNETCORE_ENVIRONMENT",
		"ENVIRONMENT"
	];

	// ── Hash computation ────────────────────────────────────────────────

	/// <summary>
	/// The hash version marker, matching <c>SharedEmitterHelpers.GeneratorMajorVersion</c>.
	/// Ensures hashes change on generator major version bumps.
	/// </summary>
	public const int HashVersion = 1;

	/// <summary>
	/// Computes a 16-character hex SHA-256 hash of the given content,
	/// prefixed with a version marker for cache-busting across generator major versions.
	/// </summary>
	public static string ComputeHash(string content)
	{
		var input = $"v{HashVersion}:{Minify(content)}";
#if NET8_0_OR_GREATER
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
		return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
#else
		using var sha = SHA256.Create();
		var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
		return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 16).ToLowerInvariant();
#endif
	}

	/// <summary>
	/// Builds full settings JSON by merging analysis configuration and index settings
	/// into the base settings JSON. Returns the base settings unchanged when no overrides are present.
	/// </summary>
	public static string BuildFullSettingsJson(
		string baseSettingsJson,
		Func<AnalysisBuilder, AnalysisBuilder>? configureAnalysis,
		IReadOnlyDictionary<string, string>? indexSettings
	)
	{
		var settings = baseSettingsJson;

		if (configureAnalysis != null)
		{
			var builder = new AnalysisBuilder();
			var result = configureAnalysis(builder);
			if (result.HasConfiguration)
				settings = result.Build().MergeIntoSettings(settings);
		}

		if (indexSettings != null && indexSettings.Count > 0)
		{
			var node = JsonNode.Parse(settings) ?? new JsonObject();
			var obj = node.AsObject();
			foreach (var kv in indexSettings.OrderBy(x => x.Key, StringComparer.Ordinal))
				obj[kv.Key] = kv.Value;
			settings = node.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = false
			});
		}

		return settings;
	}

	private static string Minify(string json)
	{
		var sb = new StringBuilder();
		var inString = false;
		var escaped = false;

		foreach (var c in json)
		{
			if (inString)
			{
				// a backslash escapes the next character only; "\\" is an escaped backslash and does not escape the quote after it
				if (escaped)
					escaped = false;
				else if (c == '\\')
					escaped = true;
				else if (c == '"')
					inString = false;
				sb.Append(c);
				continue;
			}

			if (c == '"')
				inString = true;
			if (inString || !char.IsWhiteSpace(c))
				sb.Append(c);
		}

		return sb.ToString();
	}
}
