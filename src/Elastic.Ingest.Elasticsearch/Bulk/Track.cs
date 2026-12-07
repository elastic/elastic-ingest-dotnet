// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Ingest.Elasticsearch.Bulk;

/// <summary>
/// Which extra fields of each item a <c>_bulk</c> response should report: <see cref="Serialization.BulkResponseItem.Id"/>,
/// <see cref="Serialization.BulkResponseItem.Index"/>, <see cref="Serialization.BulkResponseItem.FailureStore"/> and/or <see cref="Serialization.BulkResponseItem.ExecutedPipelines"/> and/or the <see cref="Outcome"/> of the write. Combine them with <c>|</c>.
/// <para>They are the only way to learn a server generated id or the concrete index behind an alias or data stream.
/// Neither is reported by default: they make responses bigger and cost an allocation per item, and many workloads
/// (for example logs written to a data stream) do not need them.</para>
/// </summary>
[Flags]
public enum Track
{
	/// <summary>Report neither. <c>Id</c> and <c>Index</c> stay <c>null</c>.</summary>
	None = 0,

	/// <summary>Report the <c>_id</c> of each item: the id Elasticsearch generated, or the explicit id echoed back.</summary>
	Id = 1,

	/// <summary>Report the concrete <c>_index</c> that received each item, for example the backing index behind an alias or data stream.</summary>
	Index = 2,

	/// <summary>
	/// Report the failure store status of each item, see <see cref="Serialization.BulkResponseItem.FailureStore"/>.
	/// Elasticsearch only reports it when it has something to say, which is in practice for documents that failed in a data stream.
	/// </summary>
	FailureStore = 4,

	/// <summary>
	/// Report the ingest pipelines that ran for each item, see <see cref="Serialization.BulkResponseItem.ExecutedPipelines"/>.
	/// Elasticsearch only lists them for an <c>index</c> or <c>create</c> that asked for it: set <c>ListExecutedPipelines</c> on the sender or channel
	/// options for every item, or use <see cref="BulkAction.WithListExecutedPipelines"/> for single documents.
	/// </summary>
	ExecutedPipelines = 8,

	/// <summary>
	/// Report what the write did, see <see cref="Serialization.BulkResponseItem.Result"/>, <see cref="Serialization.BulkResponseItem.Version"/>,
	/// <see cref="Serialization.BulkResponseItem.SeqNo"/> and <see cref="Serialization.BulkResponseItem.PrimaryTerm"/>: whether the document was created,
	/// updated, deleted or left alone, and the numbers to give <see cref="BulkAction.WithIfSeqNo"/> in a later write.
	/// The response carries the result and the version anyway, so they are read into the item together with the sequence number and the primary term
	/// this flag asks for, and not for items of a sender that did not ask: those stay shared instances that allocate nothing.
	/// </summary>
	Outcome = 16
}
