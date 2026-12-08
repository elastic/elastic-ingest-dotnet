// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// What a step added to a sync workflow can read from its <see cref="IngestContext"/>. The prepare steps (after the start) and the complete steps
/// (after the built-in completion) have all of them; the pre-bootstrap steps have none, because nothing is resolved yet.
/// </summary>
public static class WorkflowKeys
{
	/// <summary>Whether the run reindexes or writes to both indices.</summary>
	public static readonly ContextKey<IngestSyncStrategy> Strategy = new("workflow.strategy");

	/// <summary>The batch timestamp of the run.</summary>
	public static readonly ContextKey<DateTimeOffset> BatchTimestamp = new("workflow.batch-timestamp");

	/// <summary>The write alias of the primary index.</summary>
	public static readonly ContextKey<string> PrimaryWriteAlias = new("workflow.primary-write-alias");

	/// <summary>The write alias of the secondary index.</summary>
	public static readonly ContextKey<string> SecondaryWriteAlias = new("workflow.secondary-write-alias");

	/// <summary>What the primary is read through: its read alias, or its write alias without one.</summary>
	public static readonly ContextKey<string> PrimaryReadAlias = new("workflow.primary-read-alias");

	/// <summary>What the secondary is read through: its read alias, or its write alias without one.</summary>
	public static readonly ContextKey<string> SecondaryReadAlias = new("workflow.secondary-read-alias");

	/// <summary>The backfills of the indices a delta run rolled over. Only the delta workflow has it.</summary>
	public static readonly ContextKey<IRolloverBackfills> RolloverBackfills = new("workflow.rollover-backfills");
}

/// <summary>The backfills of the indices a delta run rolled over, which have to finish before the first document is written.</summary>
public interface IRolloverBackfills
{
	/// <summary>
	/// Reindexes each rolled-over index from the one it replaced, yielding progress on each poll, and moves the write alias when it finished.
	/// Yields nothing when no index rolled over. Cancellable and resumable: the next start finds the backfills that did not swap again.
	/// </summary>
	System.Collections.Generic.IAsyncEnumerable<RolloverBackfillProgress> BackfillRolledOverIndicesAsync(System.Threading.CancellationToken ct = default);
}
