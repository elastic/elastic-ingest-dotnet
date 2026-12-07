// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Channels;

/// <summary>
/// Where a pull run (<c>IngestAllAsync</c>) is, told to its progress callback after every batch settled. The callback is called one
/// call at a time, never concurrently, so it needs no lock; a callback that throws ends the run with that exception.
/// </summary>
public readonly struct IngestProgress
{
	/// <summary>Creates a progress report.</summary>
	public IngestProgress(long read, long batches, long batchesSettled, long itemsSettled, long failed)
	{
		Read = read;
		Batches = batches;
		BatchesSettled = batchesSettled;
		ItemsSettled = itemsSettled;
		Failed = failed;
	}

	/// <summary>The items read from the source so far.</summary>
	public long Read { get; }

	/// <summary>The batches started so far.</summary>
	public long Batches { get; }

	/// <summary>The batches whose export ended.</summary>
	public long BatchesSettled { get; }

	/// <summary>The items in the batches that ended.</summary>
	public long ItemsSettled { get; }

	/// <summary>The items of ended batches that were not persisted: still failing after retries, or lost with their request.</summary>
	public long Failed { get; }

	/// <summary>The items of ended batches that were persisted.</summary>
	public long Succeeded => ItemsSettled - Failed;
}
