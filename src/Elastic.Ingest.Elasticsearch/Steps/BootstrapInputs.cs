// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>What the bootstrap steps of a channel are told about it. Plain data: nothing in it changes during a run.</summary>
public sealed record BootstrapInputs
{
	/// <summary>The name of the index template, and the prefix of its component templates.</summary>
	public required string TemplateName { get; init; }

	/// <summary>The index pattern of the index template.</summary>
	public required string TemplateWildcard { get; init; }

	/// <summary>The concrete index the channel writes to, when it writes to one. A wildcard target has none.</summary>
	public string? IndexName { get; init; }

	/// <summary>Returns the mappings JSON for the component templates.</summary>
	public Func<string>? GetMappingsJson { get; init; }

	/// <summary>Returns the settings that go with the mappings (analysis settings and the like).</summary>
	public Func<string>? GetMappingSettings { get; init; }

	/// <summary>Index settings written to the settings component template.</summary>
	public IReadOnlyDictionary<string, string>? IndexSettings { get; init; }

	/// <summary>The data stream type (<c>logs</c>, <c>metrics</c>) the built-in component templates are inferred from.</summary>
	public string? DataStreamType { get; init; }

	/// <summary>The <c>mapping_version</c> of the deployment, stored in the templates and compared before they are written.</summary>
	public string? MappingVersion { get; init; }

	/// <summary>Whether the mappings extend the AI index base mapping.</summary>
	public bool AiIndex { get; init; }

	/// <summary>
	/// Set when the channel writes to an index it found behind the write alias: the template hash that made it reusable. The mapping of that
	/// index is only patched when the channel's own hash is the same, because otherwise the run moves to a new index.
	/// </summary>
	public string? PatchExistingIndexOnlyWithHash { get; init; }
}
