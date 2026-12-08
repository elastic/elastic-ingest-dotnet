// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Ingest.Elasticsearch;

/// <summary>Controls whether and how a channel bootstraps its target indices or data streams.</summary>
public enum BootstrapMethod
{
	/// <summary>
	/// No bootstrap of Elasticsearch occurs: the templates and indices are managed elsewhere, or the credentials cannot manage them.
	/// </summary>
	None,

	/// <summary>
	/// Bootstrap Elasticsearch silently, ignoring any failures to do so: a channel that could not bootstrap exports anyway.
	/// </summary>
	Silent,

	/// <summary>
	/// Bootstraps Elasticsearch and throws exceptions if it fails to do so. A channel that bootstraps itself rejects the items of the export
	/// that asked for the bootstrap, and tries again with the next one. The default of a channel.
	/// </summary>
	Failure
}
