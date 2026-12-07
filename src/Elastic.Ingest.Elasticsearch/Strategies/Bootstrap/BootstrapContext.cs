// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Strategies;

/// <summary>
/// Shared context passed to bootstrap steps. Steps derive template names, JSON, etc.
/// from the TypeContext.
/// </summary>
public class BootstrapContext
{
	/// <summary> The transport to use for Elasticsearch API calls. </summary>
	public required ITransport Transport { get; init; }

	/// <summary> The bootstrap method controlling error handling. </summary>
	public BootstrapMethod BootstrapMethod { get; init; }

	/// <summary>
	/// The hash of the channel's settings and mappings.
	/// Set by the bootstrap process (e.g. <c>ComponentTemplateStep</c>) before template steps run.
	/// </summary>
	public string ChannelHash { get; internal set; } = string.Empty;

	/// <summary> Whether the Elasticsearch instance is serverless. Lazily detected. </summary>
	public bool IsServerless { get; internal set; }

	/// <summary> The template name for bootstrap. </summary>
	public required string TemplateName { get; init; }

	/// <summary>
	/// The concrete name of the index the channel writes to, when it is a single fixed name.
	/// <see langword="null"/> for wildcard targets. Used by <c>IndexMappingPatchStep</c> to patch an existing index.
	/// </summary>
	public string? IndexName { get; init; }

	/// <summary>
	/// Fields that exist in the index with a different type than the mapping wants. Set by
	/// <c>IndexMappingPatchStep</c>; a mapping update cannot change these, only reindexing can.
	/// </summary>
	public IReadOnlyList<string> MappingConflicts { get; internal set; } = Array.Empty<string>();

	/// <summary>
	/// When set, <c>IndexMappingPatchStep</c> only patches the existing index if <see cref="ChannelHash"/> equals it. See
	/// <see cref="IngestChannelOptions{TEvent}.PatchExistingIndexOnlyWithHash"/>.
	/// </summary>
	internal string? PatchExistingIndexOnlyWithHash { get; init; }

	/// <summary> The template wildcard pattern for bootstrap. </summary>
	public required string TemplateWildcard { get; init; }

	/// <summary>
	/// Function to get the mappings JSON for the component template.
	/// </summary>
	public Func<string>? GetMappingsJson { get; init; }

	/// <summary>
	/// Function to get settings that accompany mappings (analysis settings, etc.).
	/// </summary>
	public Func<string>? GetMappingSettings { get; init; }

	/// <summary>
	/// Additional index settings to include in the settings component template
	/// (e.g. <c>index.default_pipeline</c>).
	/// </summary>
	public IReadOnlyDictionary<string, string>? IndexSettings { get; init; }

	/// <summary>
	/// Data stream type (e.g. "logs", "metrics") for inferring built-in component templates.
	/// </summary>
	public string? DataStreamType { get; init; }

	/// <summary>
	/// Data stream lifecycle retention period (e.g. "30d").
	/// Set by <c>DataStreamLifecycleStep</c> for <c>DataStreamTemplateStep</c> to embed.
	/// </summary>
	public string? DataStreamLifecycleRetention { get; internal set; }

	/// <summary>
	/// Optional mapping version for version-aware bootstrap guards.
	/// <para>
	/// When set, the version is stored in <c>_meta.mapping_version</c> on templates. During bootstrap,
	/// if the remote template has a higher <c>mapping_version</c> than the local one, bootstrap is
	/// skipped to prevent an older deployment from overwriting a newer one's templates.
	/// </para>
	/// <para>
	/// When <see langword="null"/> (the default), bootstrap uses hash-only comparison — the existing behavior.
	/// </para>
	/// </summary>
	public string? MappingVersion { get; init; }

	/// <summary>
	/// Whether the type is an Elasticsearch AI index (<c>AiIndex = true</c> on the mapping attribute).
	/// <para>
	/// The index template then composes the <c>ai-index@mappings</c> and <c>ai-index@custom</c>
	/// component templates when the cluster has them, and uses a priority above Elasticsearch's own
	/// <c>ai-index-*</c> templates so that it applies to indices with those names.
	/// </para>
	/// </summary>
	public bool AiIndex { get; init; }
}
