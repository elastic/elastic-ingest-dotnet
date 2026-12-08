// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Mapping;
using static System.Globalization.CultureInfo;

namespace Elastic.Ingest.Elasticsearch.Strategies;

/// <summary>
/// Where documents go: an immutable description of the bulk URL, the bulk operation header of a document and the names to refresh. It
/// makes no network calls and holds no state, so one target can be shared by any number of channels.
/// </summary>
/// <typeparam name="TDocument">The type of the documents written to the target.</typeparam>
public sealed class IngestTarget<TDocument>
{
	private readonly Func<TDocument, string, Func<string, string, HashedBulkUpdate>?, BulkAction> _header;

	internal IngestTarget(string bulkUrl, string refreshTargets, Func<TDocument, string, Func<string, string, HashedBulkUpdate>?, BulkAction> header)
	{
		BulkUrl = bulkUrl;
		RefreshTargets = refreshTargets;
		_header = header;
	}

	/// <summary>The bulk URL path and query string requests to the target are sent to.</summary>
	public string BulkUrl { get; }

	/// <summary>The indices or data streams to refresh after writing.</summary>
	public string RefreshTargets { get; }

	/// <summary>
	/// Creates the bulk operation header for a document.
	/// </summary>
	/// <param name="document">The document to write.</param>
	/// <param name="channelHash">The hash of the templates of the channel, part of the content hash of a document.</param>
	/// <param name="hashUpdate">
	/// What to do when the content hash of a document matches the stored one, given the hash field and the combined hash. Without it a match
	/// changes nothing.
	/// </param>
	public BulkAction CreateBulkOperationHeader(TDocument document, string channelHash, Func<string, string, HashedBulkUpdate>? hashUpdate = null) =>
		_header(document, channelHash, hashUpdate);
}

/// <summary>Says where documents go: creates the <see cref="IngestTarget{TDocument}"/> of an index, a data stream or a wired stream.</summary>
public static class IngestTarget
{
	private static readonly BulkAction FixedCreate = BulkAction.Create();

	/// <summary>Writes <c>create</c> operations to a data stream.</summary>
	/// <typeparam name="TDocument">The type of the documents written to the target.</typeparam>
	/// <param name="dataStreamName">The data stream name, e.g. <c>logs-nginx.access-production</c>.</param>
	/// <param name="baseBulkPathAndQuery">The bulk path and query string without the target.</param>
	public static IngestTarget<TDocument> DataStream<TDocument>(string dataStreamName, string baseBulkPathAndQuery) =>
		new($"{dataStreamName}/{baseBulkPathAndQuery}", dataStreamName, static (_, _, _) => FixedCreate);

	/// <summary>Writes <c>create</c> operations to a wired stream, through the bulk path of its ingest endpoint.</summary>
	/// <typeparam name="TDocument">The type of the documents written to the target.</typeparam>
	/// <param name="baseBulkPathAndQuery">The bulk path and query string without the target.</param>
	/// <param name="endpoint">The ingest endpoint of the stream.</param>
	public static IngestTarget<TDocument> WiredStream<TDocument>(
		string baseBulkPathAndQuery,
		WiredStreamIngestEndpoint endpoint = WiredStreamIngestEndpoint.Logs
	) => WiredStream<TDocument>(baseBulkPathAndQuery, endpoint.ToBulkPathPrefix());

	/// <summary>Writes <c>create</c> operations to a wired stream, through the bulk path with the given prefix.</summary>
	/// <typeparam name="TDocument">The type of the documents written to the target.</typeparam>
	/// <param name="baseBulkPathAndQuery">The bulk path and query string without the target.</param>
	/// <param name="bulkPathPrefix">The prefix of the bulk path.</param>
	public static IngestTarget<TDocument> WiredStream<TDocument>(string baseBulkPathAndQuery, string bulkPathPrefix) =>
		new($"{bulkPathPrefix}/{baseBulkPathAndQuery}", bulkPathPrefix, static (_, _, _) => FixedCreate);

	/// <summary>
	/// Writes to an index: the index name, document id and content hash come from the type context. A document with an id is indexed, one
	/// without is created, and one with a content hash is written with the scripted hash upsert.
	/// </summary>
	/// <typeparam name="TDocument">The type of the documents written to the target.</typeparam>
	/// <param name="typeContext">The type context of the documents.</param>
	/// <param name="indexFormat">The index name, or a format with the timestamp of a document as its argument.</param>
	/// <param name="baseBulkPathAndQuery">The bulk path and query string without the target.</param>
	public static IngestTarget<TDocument> Index<TDocument>(ElasticsearchTypeContext typeContext, string indexFormat, string baseBulkPathAndQuery)
	{
		var url = baseBulkPathAndQuery;
		var skipIndexName = false;

		// a format that does not change with the timestamp is a fixed index name: the URL carries it and the operations need not
		if (string.Format(InvariantCulture, indexFormat, DateTimeOffset.UtcNow).Equals(indexFormat, StringComparison.Ordinal))
		{
			url = $"{indexFormat}/{baseBulkPathAndQuery}";
			skipIndexName = true;
		}

		var refreshTargets = skipIndexName ? indexFormat : string.Format(InvariantCulture, indexFormat, "*");

		BulkAction Header(TDocument document, string channelHash, Func<string, string, HashedBulkUpdate>? hashUpdate)
		{
			var indexTime = typeContext.GetTimestamp != null ? typeContext.GetTimestamp(document!) ?? DateTimeOffset.Now : DateTimeOffset.Now;
			var index = skipIndexName ? null : IndexNameFormat.Format(indexFormat, indexTime);
			var id = typeContext.GetId?.Invoke(document!);

			// Content hash-based scripted upsert. The channel hash (derived from the template settings and mappings) is part of the combined hash,
			// so that a mapping or settings change invalidates every content hash and documents are written again even when their content is not new.
			if (!string.IsNullOrWhiteSpace(channelHash) && id != null && typeContext.GetContentHash is not null)
			{
				var contentHash = typeContext.GetContentHash(document!);
				if (contentHash != null)
				{
					var field = typeContext.ContentHashFieldName ?? "content_hash";
					var combinedHash = HashedBulkUpdate.CreateHash(channelHash, contentHash);
					var hashInfo = hashUpdate != null ? hashUpdate(field, combinedHash) : new HashedBulkUpdate(field, combinedHash);
					return BulkAction.ScriptedHashUpsert(id, hashInfo, index);
				}
			}

			return !string.IsNullOrWhiteSpace(id) ? BulkAction.Index(id, index) : BulkAction.Create(null, index);
		}

		return new(url, refreshTargets, Header);
	}
}
