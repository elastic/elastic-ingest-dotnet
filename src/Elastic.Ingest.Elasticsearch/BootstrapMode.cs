// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Ingest.Elasticsearch;

/// <summary>When a channel bootstraps the templates and the index it writes to.</summary>
public enum BootstrapMode
{
	/// <summary>
	/// The caller bootstraps, by calling <c>BootstrapElasticsearchAsync</c> (or the synchronous one) before it writes. This is the default.
	/// </summary>
	Manual,

	/// <summary>
	/// The channel bootstraps by itself, once, before its first export, with <see cref="IngestChannelOptionsBase{TEvent}.BootstrapMethod"/>.
	/// Nothing happens when the channel is constructed and nothing blocks: writes are buffered while the bootstrap runs, and exported when it
	/// is done. This is how a channel is made inside a constructor that cannot await, such as a logging sink.
	/// <para>
	/// With <see cref="Elastic.Ingest.Elasticsearch.BootstrapMethod.Failure"/> a bootstrap that fails rejects the items of the export that
	/// asked for it, through the channel's callbacks, and the next export tries again. With
	/// <see cref="Elastic.Ingest.Elasticsearch.BootstrapMethod.Silent"/> a bootstrap that fails is ignored and the export goes ahead.
	/// </para>
	/// </summary>
	BeforeFirstExport
}
