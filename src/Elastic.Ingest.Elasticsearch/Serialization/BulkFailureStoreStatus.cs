// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Ingest.Elasticsearch.Serialization;

/// <summary>
/// What Elasticsearch reported about the failure store of a data stream for one item of a <c>_bulk</c> response,
/// see <see cref="BulkResponseItem.FailureStore"/>. Only reported when requested with <see cref="Bulk.Track.FailureStore"/>.
/// </summary>
public enum BulkFailureStoreStatus
{
	/// <summary>The response did not say: it was not requested, or Elasticsearch had nothing to report for the item.</summary>
	NotReported = 0,

	/// <summary>The document was rejected from the data stream and stored in its failure store.</summary>
	Used = 1,

	/// <summary>The document was rejected from the data stream, and from its failure store too. It is lost.</summary>
	Failed = 2,

	/// <summary>The document was rejected and the data stream has no failure store enabled.</summary>
	NotEnabled = 3,

	/// <summary>A status Elasticsearch reported that this library does not know.</summary>
	Unknown = 4
}
