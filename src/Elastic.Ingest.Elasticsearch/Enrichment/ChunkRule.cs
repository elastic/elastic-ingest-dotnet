// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;

namespace Elastic.Ingest.Elasticsearch.Enrichment;

/// <summary>What the enrichment does with a chunk after its ES|QL completion answered.</summary>
internal enum ChunkVerdict
{
	/// <summary>The chunk completed, its answer is used.</summary>
	Accept,

	/// <summary>The chunk failed in a way that may pass with fewer documents: it is cut in halves and run again.</summary>
	Split,

	/// <summary>The chunk failed in that way but is already as small as it may get: its documents are counted as failed.</summary>
	GiveUpAtMinimum,

	/// <summary>The chunk failed and splitting cannot help: not retryable, retries used up, or the run is stopping.</summary>
	Fail
}

/// <summary>
/// The split-and-retry rule of the enrichment, as pure functions: whether a chunk is retried, how small the halves are and how a list is
/// cut. Each retry halves the chunk and is bounded by the depth, so a chunk is tried at most <c>maxRetries + 1</c> times along any path.
/// </summary>
internal static class ChunkRule
{
	/// <param name="hasError">The completion failed.</param>
	/// <param name="retryable">The failure was a timeout, throttling or a server error.</param>
	/// <param name="depth">How many times the documents of the chunk were split already.</param>
	/// <param name="maxRetries">How many times they may be.</param>
	/// <param name="size">The number of documents in the chunk.</param>
	/// <param name="minBatch">The smallest chunk a split may produce.</param>
	/// <param name="stopping">The run was asked to stop.</param>
	public static ChunkVerdict Decide(bool hasError, bool retryable, int depth, int maxRetries, int size, int minBatch, bool stopping)
	{
		if (!hasError)
			return ChunkVerdict.Accept;
		if (!retryable || depth >= maxRetries || stopping)
			return ChunkVerdict.Fail;
		return RetrySize(size, minBatch) < size ? ChunkVerdict.Split : ChunkVerdict.GiveUpAtMinimum;
	}

	/// <summary>The size of the pieces a chunk of <paramref name="size"/> is cut into: half of it, rounded up, and not less than <paramref name="minBatch"/>.</summary>
	public static int RetrySize(int size, int minBatch) => Math.Max((size + 1) / 2, minBatch);

	/// <summary>Cuts a list into consecutive pieces of <paramref name="chunkSize"/>, the last one shorter when the list does not divide.</summary>
	public static List<List<T>> Chunk<T>(List<T> source, int chunkSize)
	{
		var chunks = new List<List<T>>();
		for (var i = 0; i < source.Count; i += chunkSize)
			chunks.Add(source.GetRange(i, Math.Min(chunkSize, source.Count - i)));
		return chunks;
	}
}
