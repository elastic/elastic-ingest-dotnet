// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Collections.Generic;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>The context keys of the bootstrap steps.</summary>
public static class BootstrapKeys
{
	/// <summary>What the steps are told about the channel. Set before the first step runs.</summary>
	public static readonly ContextKey<BootstrapInputs> Inputs = new("bootstrap inputs");

	/// <summary>Whether the cluster is serverless. Set before the first step runs.</summary>
	public static readonly ContextKey<bool> IsServerless = new("is serverless");

	/// <summary>The hash of the component templates a channel renders. Set by <see cref="ComponentTemplateStep"/>.</summary>
	public static readonly ContextKey<string> ChannelHash = new("channel hash");

	/// <summary>The mapping fields of an existing index that have a type other than the one the channel maps. Set by <see cref="IndexMappingPatchStep"/>.</summary>
	public static readonly ContextKey<IReadOnlyList<string>> MappingConflicts = new("mapping conflicts");

	/// <summary>The keys that are set before the first step of a bootstrap plan runs.</summary>
	public static IReadOnlyList<ContextKey> Available { get; } =
	[
		Inputs,
		IsServerless
	];
}
