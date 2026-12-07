// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>What the start of a sync orchestrator found and built.</summary>
internal sealed class SyncStartResult<TEvent> where TEvent : class
{
	public required IngestChannel<TEvent> Primary { get; init; }
	public required IngestChannel<TEvent> Secondary { get; init; }
	public required string PrimaryIndexName { get; init; }
	public required string SecondaryIndexName { get; init; }
	public required IngestSyncStrategy Strategy { get; init; }
	public required bool PrimaryRolledOver { get; init; }
	public required bool SecondaryRolledOver { get; init; }
	public required IndexRolloverInfo PrimaryRollover { get; init; }
	public required IndexRolloverInfo SecondaryRollover { get; init; }
	public string? SecondaryReindexTarget { get; init; }
	public DateTimeOffset ReindexCutoff { get; init; }
}

/// <summary>
/// The start both sync orchestrators share: decide per side whether the index behind the write alias is reused, bootstrap it, fall back to
/// a new index when the reuse was wrong, decide the sync mode, and for Reindex mode find the secondary index and the cutoff. The channels
/// it created are owned by the caller, also when it throws.
/// </summary>
internal sealed class SyncStart<TEvent> where TEvent : class
{
	public required ITransport Transport { get; init; }
	public required ElasticsearchTypeContext PrimaryTypeContext { get; init; }
	public required ElasticsearchTypeContext SecondaryTypeContext { get; init; }
	public required string PrimaryWriteAlias { get; init; }
	public required string SecondaryWriteAlias { get; init; }
	public required DateTimeOffset BatchTimestamp { get; init; }
	public required string BatchIndexDateField { get; init; }
	public required BootstrapMethod Method { get; init; }
	public bool ForceReindex { get; init; }
	public Action<IngestChannelOptions<TEvent>>? ConfigurePrimary { get; init; }
	public Action<IngestChannelOptions<TEvent>>? ConfigureSecondary { get; init; }
	public Action<IndexRolloverInfo>? OnRolloverDecision { get; init; }

	/// <summary>Creates the channels. <paramref name="setPrimary"/> and <paramref name="setSecondary"/> hand each one to the caller as soon as it exists, so a failure leaves nothing behind.</summary>
	public async Task<SyncStartResult<TEvent>> RunAsync(
		Action<IngestChannel<TEvent>> setPrimary,
		Action<IngestChannel<TEvent>> setSecondary,
		CancellationToken ctx
	)
	{
		// Primary: if the template hash already matches and the write alias exists, write to the existing concrete index instead of a new date-stamped one.
		var (reusePrimary, reusePrimaryHash) = await SyncOps.TryResolveReusableIndexAsync(Transport, PrimaryTypeContext, PrimaryWriteAlias, ctx).ConfigureAwait(
			false
		);

		var primaryOpts = new IngestChannelOptions<TEvent>(Transport, PrimaryTypeContext, BatchTimestamp, indexNameOverride: reusePrimary)
		{
			PatchExistingIndexOnlyWithHash = reusePrimary != null ? reusePrimaryHash : null,
			HashUpdate = PrimaryTypeContext.GetContentHash != null
				? (fieldName, combinedHash) => IncrementalSyncOrchestrator<TEvent>.CreateHashMatchUpdate(
					fieldName,
					combinedHash,
					BatchIndexDateField,
					BatchTimestamp,
					ForceReindex
				)
				: null
		};
		ConfigurePrimary?.Invoke(primaryOpts);
		var primary = new IngestChannel<TEvent>(primaryOpts);
		setPrimary(primary);

		var primaryMeta = await primary.GetIndexTemplateMetaAsync(ctx).ConfigureAwait(false);
		var primaryServerHash = primaryMeta.Hash ?? string.Empty;
		await primary.BootstrapElasticsearchAsync(Method, ctx).ConfigureAwait(false);

		// If we optimistically chose reuse but the hash now differs (template evolved), or the index has fields of another type than
		// the mapping wants (only a new index can change those), fall back to a new date-stamped index.
		if (reusePrimary != null && (primaryServerHash != primary.ChannelHash || primary.MappingConflicts.Count > 0))
		{
			primary.Dispose();
			primaryOpts = new IngestChannelOptions<TEvent>(Transport, PrimaryTypeContext, BatchTimestamp);
			ConfigurePrimary?.Invoke(primaryOpts);
			primary = new IngestChannel<TEvent>(primaryOpts);
			setPrimary(primary);
			await primary.BootstrapElasticsearchAsync(Method, ctx).ConfigureAwait(false);
		}

		var primaryRolledOver = primaryServerHash != primary.ChannelHash;
		var strategy = IngestSyncStrategy.Multiplex;
		var primaryRollover = new IndexRolloverInfo("primary", primary.ChannelHash, primaryServerHash, primaryRolledOver);
		OnRolloverDecision?.Invoke(primaryRollover);

		// Secondary: the same, without a content hash.
		var secondaryExists = await Probe.ExistsAsync(Transport, SecondaryWriteAlias, ctx).ConfigureAwait(false);

		var secondaryTc = SecondaryTypeContext with
		{
			GetContentHash = null
		};
		var (reuseSecondary, reuseSecondaryHash) = await SyncOps.TryResolveReusableIndexAsync(
			Transport,
			SecondaryTypeContext,
			SecondaryWriteAlias,
			ctx
		).ConfigureAwait(false);

		var secondaryOpts = new IngestChannelOptions<TEvent>(Transport, secondaryTc, BatchTimestamp, indexNameOverride: reuseSecondary)
		{
			PatchExistingIndexOnlyWithHash = reuseSecondary != null ? reuseSecondaryHash : null
		};
		ConfigureSecondary?.Invoke(secondaryOpts);
		var secondary = new IngestChannel<TEvent>(secondaryOpts);
		setSecondary(secondary);

		var secondaryIndexName = secondary.IndexName;
		var secondaryMeta = await secondary.GetIndexTemplateMetaAsync(ctx).ConfigureAwait(false);
		var secondaryServerHash = secondaryMeta.Hash ?? string.Empty;
		await secondary.BootstrapElasticsearchAsync(Method, ctx).ConfigureAwait(false);

		if (reuseSecondary != null && (secondaryServerHash != secondary.ChannelHash || secondary.MappingConflicts.Count > 0))
		{
			secondary.Dispose();
			secondaryOpts = new IngestChannelOptions<TEvent>(Transport, secondaryTc, BatchTimestamp);
			ConfigureSecondary?.Invoke(secondaryOpts);
			secondary = new IngestChannel<TEvent>(secondaryOpts);
			setSecondary(secondary);
			await secondary.BootstrapElasticsearchAsync(Method, ctx).ConfigureAwait(false);
			secondaryIndexName = secondary.IndexName;
		}

		var secondaryRolledOver = secondaryServerHash != secondary.ChannelHash;

		// A secondary that exists is reindexed: scripted bulk upserts fail on indices with semantic_text fields. When it was rebuilt, both
		// indices are fresh, writing both directly is safe and avoids a full reindex. See SyncModeDecision in the plan.
		if (secondaryExists && !secondaryRolledOver)
			strategy = IngestSyncStrategy.Reindex;

		var secondaryRollover = new IndexRolloverInfo("secondary", secondary.ChannelHash, secondaryServerHash, secondaryRolledOver);
		OnRolloverDecision?.Invoke(secondaryRollover);

		string? secondaryReindexTarget = null;
		var cutoff = default(DateTimeOffset);
		if (strategy == IngestSyncStrategy.Reindex)
		{
			// the secondary exists and did not roll over, so it is reindexed in place
			secondaryReindexTarget = await SyncOps.ResolveExistingIndexAsync(Transport, SecondaryWriteAlias, ctx).ConfigureAwait(false);
			cutoff = await SyncOps.QueryMaxBatchDateAsync(Transport, SecondaryWriteAlias, BatchIndexDateField, ctx).ConfigureAwait(false);
		}

		return new SyncStartResult<TEvent>
		{
			Primary = primary,
			Secondary = secondary,
			PrimaryIndexName = primary.IndexName,
			SecondaryIndexName = secondaryIndexName,
			Strategy = strategy,
			PrimaryRolledOver = primaryRolledOver,
			SecondaryRolledOver = secondaryRolledOver,
			PrimaryRollover = primaryRollover,
			SecondaryRollover = secondaryRollover,
			SecondaryReindexTarget = secondaryReindexTarget,
			ReindexCutoff = cutoff,
		};
	}
}
