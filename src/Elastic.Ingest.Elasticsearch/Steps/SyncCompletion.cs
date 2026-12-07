// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>A step of a completion that is a piece of code with a name. It changes the cluster, and needs nothing from the context.</summary>
internal sealed class SyncStep(string name, Func<CancellationToken, Task> run, CompletionJournal? journal = null) : IIngestStep
{
	public string Name => name;

	public IReadOnlyCollection<ContextKey> Requires { get; } = [];

	public IReadOnlyCollection<ContextKey> Provides { get; } = [];

	public bool MutatesCluster => journal != null;

	public async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		if (journal == null)
		{
			await run(ctx).ConfigureAwait(false);
			return StepOutcome.Succeeded();
		}

		// a step that changed the cluster and finished is not repeated when the completion resumes
		if (journal.IsDone(name))
			return StepOutcome.Skipped("done before the completion was interrupted");
		journal.Mutated = true;
		await run(ctx).ConfigureAwait(false);
		journal.MarkDone(name);
		return StepOutcome.Succeeded();
	}
}

/// <summary>Requests that both sync orchestrators make, one place for each.</summary>
internal static class SyncOps
{
	public static async Task<string?> ResolveExistingIndexAsync(ITransport transport, string alias, CancellationToken ctx)
	{
		var rq = new RequestConfiguration
		{
			Accept = "text/plain"
		};
		var response = await transport.RequestAsync<StringResponse>(HttpMethod.GET, $"_cat/aliases/{alias}?h=index", null, rq, ctx).ConfigureAwait(false);
		if (!Probe.Interpret(response.ApiCallDetails, $"_cat/aliases/{alias}"))
			return null;
		var indices = (response.Body ?? string.Empty).Split(
			[
				'\r',
				'\n'
			],
			StringSplitOptions.RemoveEmptyEntries
		);
		if (indices.Length > 1)
			throw new InvalidOperationException(
				$"The alias '{alias}' points at {indices.Length} indices ({string.Join(", ", indices)}); a run cannot tell which one it replaces. Remove the alias from all but one of them."
			);
		return indices.Length == 0 ? null : indices[0].Trim();
	}

	public static async Task<(string? Index, string? Hash)> TryResolveReusableIndexAsync(
		ITransport transport,
		ElasticsearchTypeContext tc,
		string writeAlias,
		CancellationToken ctx
	)
	{
		if (tc.IndexStrategy?.DatePattern == null)
			return (null, null);

		if (!await Probe.ExistsAsync(transport, writeAlias, ctx).ConfigureAwait(false))
			return (null, null);

		var templateName = $"{tc.IndexStrategy.WriteTarget}-template";
		var meta = await Strategies.TemplateMetadataHelper.FetchMetaOrThrowAsync(transport, templateName, ctx).ConfigureAwait(false);

		if (string.IsNullOrEmpty(meta.Hash))
			return (null, null);

		return (await ResolveExistingIndexAsync(transport, writeAlias, ctx).ConfigureAwait(false), meta.Hash);
	}

	public static async Task<DateTimeOffset> QueryMaxBatchDateAsync(ITransport transport, string index, string batchIndexDateField, CancellationToken ctx)
	{
		var body =
			$$"""
			{
				"size": 0,
				"aggs": { "max_batch": { "max": { "field": "{{batchIndexDateField}}" } } }
			}
			""";
		var response = await transport.RequestAsync<StringResponse>(
			HttpMethod.POST,
			$"{index}/_search",
			PostData.String(body),
			cancellationToken: ctx
		).ConfigureAwait(false);

		if (response.ApiCallDetails.HttpStatusCode is not 200)
			return DateTimeOffset.MinValue;

		using var doc = JsonDocument.Parse(response.Body);
		if (
			doc.RootElement.TryGetProperty("aggregations", out var aggs) && aggs.TryGetProperty("max_batch", out var maxBatch) && maxBatch.TryGetProperty(
				"value_as_string",
				out var valueStr
			) && DateTimeOffset.TryParse(valueStr.GetString(), out var parsed)
		)
			return parsed;

		return DateTimeOffset.MinValue;
	}
}

/// <summary>
/// What a sync orchestrator does after its channels drained, as a plan of named steps. The plans are the two orchestrators' completions
/// written down: the request sequence is the one they always made. Failures are thrown, as before.
/// </summary>
internal sealed class SyncCompletion<TEvent> where TEvent : class
{
	public required ITransport Transport { get; init; }
	public required IngestChannel<TEvent> Primary { get; init; }
	public required IngestChannel<TEvent> Secondary { get; init; }
	public required string PrimaryWriteAlias { get; init; }
	public required string SecondaryWriteAlias { get; init; }
	public required string PrimaryIndexName { get; init; }
	public required string SecondaryIndexName { get; init; }
	public required string? SecondaryReindexTarget { get; init; }
	public required DateTimeOffset ReindexCutoff { get; init; }
	public required DateTimeOffset BatchTimestamp { get; init; }
	public required string LastUpdatedField { get; init; }
	public required string BatchIndexDateField { get; init; }
	public bool PrimaryRolledOver { get; init; }
	public Action<string, ReindexProgress>? OnReindexProgress { get; init; }
	public Action<string, DeleteByQueryProgress>? OnDeleteByQueryProgress { get; init; }

	/// <summary>What the completion has done so far, kept across attempts.</summary>
	public required CompletionJournal Journal { get; init; }

	private string? _secondaryTarget { get => Journal.SecondaryTarget; set => Journal.SecondaryTarget = value; }

	/// <summary>The completion of an incremental sync: Reindex mode also deletes what the run did not send.</summary>
	public StepPlan IncrementalPlan(IngestSyncStrategy strategy) =>
		strategy == IngestSyncStrategy.Multiplex
			? Plan(
				RefreshPrimary(),
				SwapPrimary(),
				RefreshSecondary(),
				SwapSecondary(),
				DeleteStale("primary-cleanup", PrimaryWriteAlias),
				RefreshPrimary("refresh-primary-after-cleanup")
			)
			: Plan(
				RefreshPrimary(),
				SwapPrimary(),
				EnsureSecondaryTarget(),
				ReindexUpdates(),
				PrimaryRolledOver ? DeleteStale("secondary-cleanup", () => _secondaryTarget!) : ReindexDeletes(),
				DeleteStale("primary-cleanup", PrimaryWriteAlias),
				SwapPrimary("swap-primary-after-reindex"),
				SwapSecondary(),
				RefreshPrimary("refresh-primary-after-reindex"),
				RefreshSecondary()
			);

	/// <summary>The completion of a delta sync: it never deletes.</summary>
	public StepPlan DeltaPlan(IngestSyncStrategy strategy) =>
		strategy == IngestSyncStrategy.Multiplex
			? Plan(RefreshPrimary(), SwapPrimary(), RefreshSecondary(), SwapSecondary())
			: Plan(
				RefreshPrimary(),
				SwapPrimary(),
				EnsureSecondaryTarget(),
				ReindexUpdates(),
				SwapPrimary("swap-primary-after-reindex"),
				SwapSecondary(),
				RefreshPrimary("refresh-primary-after-reindex"),
				RefreshSecondary()
			);

	/// <summary>Runs the plan. A failing step throws.</summary>
	public Task<PlanResult> RunAsync(StepPlan plan, CancellationToken ctx) =>
		StepPlanRunner.RunAsync(plan, new IngestContext(Transport, BootstrapMethod.Failure, Primary.Options.BufferOptions.TimeProvider), ctx);

	private static StepPlan Plan(params IIngestStep[] steps) => StepPlan.Create(steps);

	private SyncStep RefreshPrimary(string name = "refresh-primary") =>
		new(name, async ctx => TaskFailure.Require(await Primary.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the primary"));

	private SyncStep RefreshSecondary(string name = "refresh-secondary") =>
		new(name, async ctx => TaskFailure.Require(await Secondary.RefreshAsync(ctx).ConfigureAwait(false), "refresh of the secondary"));

	private SyncStep SwapPrimary(string name = "swap-primary") =>
		new(
			name,
			async ctx => TaskFailure.Require(await Primary.ApplyAliasesAsync(PrimaryIndexName, ctx).ConfigureAwait(false), "alias switch of the primary"),
			Journal
		);

	private SyncStep SwapSecondary(string name = "swap-secondary") =>
		new(
			name,
			async ctx => TaskFailure.Require(await Secondary.ApplyAliasesAsync(SecondaryIndexName, ctx).ConfigureAwait(false), "alias switch of the secondary"),
			Journal
		);

	// the secondary may have been removed since the start: it is then created before the reindex
	private SyncStep EnsureSecondaryTarget() =>
		new(
			"ensure-secondary-target",
			async ctx =>
			{
				var secondaryTarget = SecondaryReindexTarget;
				if (!await Probe.ExistsAsync(Transport, SecondaryWriteAlias, ctx).ConfigureAwait(false))
				{
					await Secondary.BootstrapElasticsearchAsync(BootstrapMethod.Failure, ctx).ConfigureAwait(false);
					secondaryTarget = SecondaryWriteAlias;
					await Transport.PutAsync<StringResponse>(secondaryTarget, PostData.String("{}"), ctx).ConfigureAwait(false);
				}

				_secondaryTarget = string.IsNullOrEmpty(secondaryTarget) ? SecondaryWriteAlias : secondaryTarget;
			},
			Journal
		);

	// Strict "gt": documents whose last_updated equals the cutoff were reindexed in the previous batch, and reindexing them again would wipe their AI-enriched fields.
	private SyncStep ReindexUpdates() =>
		new(
			"reindex-updates",
			ctx => ReindexAsync("reindex-updates", PrimaryWriteAlias, _secondaryTarget!, RangeQuery(LastUpdatedField, "gt", ReindexCutoff), null, ctx),
			Journal
		);

	private SyncStep ReindexDeletes() =>
		new(
			"reindex-deletes",
			ctx =>
			{
				var query = RangeQuery(BatchIndexDateField, "lt", BatchTimestamp);
				var body =
					$$"""
				{
					"source": { "index": "{{PrimaryWriteAlias}}", "query": {{query}} },
					"dest": { "index": "{{_secondaryTarget}}", "op_type": "index" },
					"script": { "source": "ctx.op = 'delete'", "lang": "painless" }
				}
				""";
				return ReindexAsync("reindex-deletes", PrimaryWriteAlias, _secondaryTarget!, null, body, ctx);
			},
			Journal
		);

	private SyncStep DeleteStale(string label, string alias) => DeleteStale(label, () => alias);

	private SyncStep DeleteStale(string label, Func<string> alias) =>
		new(
			label,
			async ctx =>
			{
				var dbq = new DeleteByQuery(
					Transport,
					new DeleteByQueryOptions
					{
						TimeProvider = Primary.Options.BufferOptions.TimeProvider,
						Index = alias(),
						QueryBody = RangeQuery(BatchIndexDateField, "lt", BatchTimestamp),
					}
				);
				await foreach (var progress in dbq.MonitorAsync(ctx).ConfigureAwait(false))
				{
					OnDeleteByQueryProgress?.Invoke(label, progress);
					TaskFailure.ThrowIfFailed(label, progress.IsCompleted, progress.Error);
				}
			},
			Journal
		);

	private async Task ReindexAsync(string label, string source, string dest, string? query, string? body, CancellationToken ctx)
	{
		var reindex = new ServerReindex(
			Transport,
			new ServerReindexOptions
			{
				TimeProvider = Primary.Options.BufferOptions.TimeProvider,
				Source = source,
				Destination = dest,
				Query = query,
				Body = body,
			}
		);
		await foreach (var progress in reindex.MonitorAsync(ctx).ConfigureAwait(false))
		{
			OnReindexProgress?.Invoke(label, progress);
			TaskFailure.ThrowIfFailed(label, progress.IsCompleted, progress.Error);
		}
	}

	private static string RangeQuery(string field, string op, DateTimeOffset timestamp) =>
		$$"""{ "range": { "{{field}}": { "{{op}}": "{{timestamp:o}}" } } }""";
}
