// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// Options for the composable <see cref="IngestChannel{TEvent}"/>.
/// Provide an <see cref="ElasticsearchTypeContext"/> for zero-config automatic strategy resolution,
/// or provide an explicit <see cref="IIngestStrategy{TEvent}"/> for full control.
/// </summary>
public class IngestChannelOptions<TEvent> : IngestChannelOptionsBase<TEvent> where TEvent : class
{
	/// <summary>
	/// Zero-config: auto-infers strategy from the <see cref="ElasticsearchTypeContext"/>.
	/// When <paramref name="batchTimestamp"/> is provided and <c>IndexPatternUseBatchDate</c> is true,
	/// the channel uses that timestamp instead of capturing <c>DateTimeOffset.UtcNow</c> at creation time.
	/// When <paramref name="indexNameOverride"/> is provided, it is used verbatim as the write target
	/// (useful for reusing an existing index behind a write alias).
	/// </summary>
	public IngestChannelOptions(
		ITransport transport,
		ElasticsearchTypeContext typeContext,
		DateTimeOffset? batchTimestamp = null,
		string? indexNameOverride = null
	) : this(transport, IngestStrategies.ForContext<TEvent>(typeContext, batchTimestamp, indexNameOverride), typeContext)
	{ }

	/// <summary>
	/// Set by the sync orchestrators when the channel writes to an index it found behind the write alias: the template hash that made it
	/// reusable. The mapping of that index is only patched when the channel's own hash is the same, because otherwise the run moves to a
	/// new index and the old one must be left as it was.
	/// </summary>
	internal string? PatchExistingIndexOnlyWithHash { get; init; }

	/// <summary>
	/// Explicit strategy with optional mapping context.
	/// </summary>
	public IngestChannelOptions(ITransport transport, IIngestStrategy<TEvent> strategy, ElasticsearchTypeContext? typeContext = null) : base(transport)
	{
		Strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
		TypeContext = typeContext;
	}

	/// <summary>
	/// What to write when the content hash of a document matches the stored one, given the hash field and the combined hash. The sync
	/// orchestrators use it to touch the batch date of a document that did not change. Without it a match changes nothing.
	/// </summary>
	public Func<string, string, HashedBulkUpdate>? HashUpdate { get; set; }

	/// <summary>
	/// The composed strategy defining all channel behaviors.
	/// </summary>
	public IIngestStrategy<TEvent> Strategy { get; }

	/// <summary>
	/// Optional mapping context for AOT safety, GetMappingsJson, and GetSettingsJson hooks.
	/// Always available in the zero-config path; optional when an explicit strategy is provided.
	/// </summary>
	public ElasticsearchTypeContext? TypeContext { get; }
}
