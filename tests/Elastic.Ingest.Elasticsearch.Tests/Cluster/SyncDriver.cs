// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Elastic.Mapping;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

public enum SyncKind
{
	Incremental,
	Delta
}

/// <summary>What one run of a sync did, as far as the caller can see.</summary>
public sealed record SyncOutcome(
	IngestSyncStrategy Strategy,
	bool Completed,
	bool PrimaryRolledOver,
	bool SecondaryRolledOver,
	string PrimaryWriteAlias,
	string SecondaryWriteAlias,
	int RequestsBefore,
	int RequestsAtFirstWrite,
	int RequestsAfter,
	IReadOnlyList<(string Label, string Kind)> Progress,
	Exception? Failure = null
);

/// <summary>
/// Runs sync orchestrators against a <see cref="ModelCluster"/>, one run after the other, each with its own batch timestamp: the index of a
/// run is named after it to the second, so runs that follow each other within a second would otherwise share an index.
/// </summary>
public sealed class SyncDriver(ModelCluster cluster, SyncKind kind)
{
	private DateTimeOffset _next = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

	public ModelCluster Cluster { get; } = cluster;

	public SyncKind Kind { get; } = kind;

	/// <summary>The batch timestamp of the next run. Each run moves it a day on.</summary>
	public DateTimeOffset NextBatch => _next;

	public const string PrimaryTarget = "primary";
	public const string SecondaryTarget = "secondary";
	public const string PrimaryRead = "primary-search";
	public const string SecondaryRead = "secondary-search";

	public static ElasticsearchTypeContext Primary(string[]? extraFields = null, string? mappingVersion = null) =>
		ModelScenario.Context(PrimaryTarget, PrimaryRead, extraFields, mappingVersion, contentHash: true);

	public static ElasticsearchTypeContext Secondary(string[]? extraFields = null, string? mappingVersion = null) =>
		ModelScenario.Context(SecondaryTarget, SecondaryRead, extraFields, mappingVersion);

	/// <summary>Documents of a run: id and content.</summary>
	public static (string Id, string Content)[] Docs(params string[] idsAndContent) =>
		idsAndContent.Select(x => x.Split('=')).Select(p => (p[0], p.Length > 1 ? p[1] : p[0])).ToArray();

	/// <summary>Starts a run, writes the documents, completes it. The orchestrator is disposed again at the end.</summary>
	public async Task<SyncOutcome> RunAsync(
		IEnumerable<(string Id, string Content)> docs,
		ElasticsearchTypeContext? primary = null,
		ElasticsearchTypeContext? secondary = null,
		bool forceReindex = false,
		BootstrapMethod method = BootstrapMethod.Failure
	)
	{
		var batch = _next;
		_next = _next.AddDays(1);
		primary ??= Primary();
		secondary ??= Secondary();
		var progress = new List<(string, string)>();
		var requestsBefore = Cluster.Requests.Count;

		ISyncOrchestrator<ModelDocument> orchestrator = Kind == SyncKind.Incremental
			? IngestWorkflows.IncrementalSync<ModelDocument>(Cluster.Transport, primary, secondary, o =>
			{
				o.BatchTimestamp = batch;
				o.ForceReindex = forceReindex;
				o.ConfigurePrimary = c => c.SerializerContext = ModelContext.Default;
				o.ConfigureSecondary = c => c.SerializerContext = ModelContext.Default;
				o.OnReindexProgress = (label, _) => progress.Add((label, "reindex"));
				o.OnDeleteByQueryProgress = (label, _) => progress.Add((label, "delete-by-query"));
			})
			: IngestWorkflows.DeltaSync<ModelDocument>(Cluster.Transport, primary, secondary, o =>
			{
				o.BatchTimestamp = batch;
				o.ConfigurePrimary = c => c.SerializerContext = ModelContext.Default;
				o.ConfigureSecondary = c => c.SerializerContext = ModelContext.Default;
				o.OnReindexProgress = (label, _) => progress.Add((label, "reindex"));
			});
		using var _ = orchestrator;

		var context = await orchestrator.StartAsync(method);
		if (orchestrator is IDeltaSyncOrchestrator<ModelDocument> delta)
			await foreach (var step in delta.BackfillRolledOverIndicesAsync())
				progress.Add((step.Label, "backfill"));

		var requestsAtFirstWrite = Cluster.Requests.Count;
		foreach (var (id, content) in docs)
			if (!orchestrator.TryWrite(new ModelDocument { Id = id, Content = content }))
				throw new InvalidOperationException($"the orchestrator refused document {id}");

		var completed = await orchestrator.CompleteAsync(TimeSpan.FromSeconds(30));
		return new SyncOutcome(
			orchestrator.Strategy, completed,
			context.PrimaryRollover?.RolledOver ?? false, context.SecondaryRollover?.RolledOver ?? false,
			context.PrimaryWriteAlias, context.SecondaryWriteAlias,
			requestsBefore, requestsAtFirstWrite, Cluster.Requests.Count, progress);
	}

	/// <summary>The documents a read alias answers with, as id to content.</summary>
	public SortedDictionary<string, string> Content(string expression) =>
		new(Cluster.DocsOf(expression).ToDictionary(d => d.Key, d => d.Value["content"]!.GetValue<string>()), StringComparer.Ordinal);
}
