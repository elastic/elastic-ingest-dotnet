// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// How a sync writes its documents, as a pure function of what the start found. A secondary that exists is reindexed from the primary:
/// writing to it directly would use scripted upserts, which fail on indices with <c>semantic_text</c> fields. When the secondary was
/// rebuilt, both indices are fresh and are written directly, which avoids a full reindex. Everything else is written to both.
/// </summary>
internal static class SyncModeDecision
{
	/// <param name="secondaryExists">The write alias of the secondary existed before the run.</param>
	/// <param name="primaryRolledOver">The primary got a new index because its template changed. It does not decide the mode: a secondary that is still good is reindexed whatever the primary did.</param>
	/// <param name="secondaryRolledOver">The secondary got a new index because its template changed.</param>
	public static IngestSyncStrategy Decide(bool secondaryExists, bool primaryRolledOver, bool secondaryRolledOver) =>
		secondaryExists && !secondaryRolledOver ? IngestSyncStrategy.Reindex : IngestSyncStrategy.Multiplex;
}
