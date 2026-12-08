// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// Holds <see cref="ModelCluster"/> to a real cluster: the same runs go through the model and through the cluster named by
/// <c>INGEST_PARITY_URL</c> and <c>INGEST_PARITY_API_KEY</c>, and what a caller can observe must be the same. Without them the tests do nothing.
/// Everything the real run creates carries a prefix of its own and is deleted afterwards.
/// </summary>
public class ClusterParityTests
{
	private static readonly string?[][] Scenario =
	[
		["a=x", "b=y"], // first run
		["a=x", "c=z"], // b is gone from an incremental sync, and stays in a delta
		["a=w", "c=z"], // a changed
		["a=w", "c=z"], // nothing changed: the hash matches, and the scripted upsert leaves the documents alone
	];

	private static ITransport? RealTransport()
	{
		var url = Environment.GetEnvironmentVariable("INGEST_PARITY_URL");
		var key = Environment.GetEnvironmentVariable("INGEST_PARITY_API_KEY");
		if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
			return null;
		return new DistributedTransport(new TransportConfigurationDescriptor(new SingleNodePool(new Uri(url))).Authentication(new ApiKey(key)).RequestTimeout(TimeSpan.FromSeconds(60)));
	}

	[Test]
	[Arguments(SyncKind.Incremental, new[] { 0, 0, 0, 0 })]
	[Arguments(SyncKind.Incremental, new[] { 0, 1, 1, 1 })]
	[Arguments(SyncKind.Delta, new[] { 0, 0, 0, 0 })]
	[Arguments(SyncKind.Delta, new[] { 0, 1, 1, 1 })]
	public async Task TheModelAndARealClusterAgreeOnWhatARunLeaves(SyncKind kind, int[] primaryVariants)
	{
		var real = RealTransport();
		if (real is null)
			return;

		var prefix = "parity-" + Guid.NewGuid().ToString("N")[..10];
		var model = new ModelCluster();
		var driver = new SyncDriver(model, kind);
		var batch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
		try
		{
			for (var i = 0; i < Scenario.Length; i++)
			{
				var docs = Docs(Scenario[i].Select(d => d!).ToArray());
				string[]? fields = primaryVariants[i] == 1 ? ["added"] : null;
				var expected = await driver.RunAsync(docs, Primary(fields), Secondary());

				var primary = ModelScenario.Context(prefix + "-primary", prefix + "-primary-search", fields, contentHash: true);
				var secondary = ModelScenario.Context(prefix + "-secondary", prefix + "-secondary-search");
				var pinned = batch;
				ISyncOrchestrator<ModelDocument> run = kind == SyncKind.Incremental
					? IngestWorkflows.IncrementalSync<ModelDocument>(real, primary, secondary, o => Configure(o, pinned))
					: IngestWorkflows.DeltaSync<ModelDocument>(real, primary, secondary, o => Configure(o, pinned));
				batch = batch.AddDays(1);
				using (run)
				{
					var context = await run.StartAsync(BootstrapMethod.Failure);
					if (run is IDeltaSyncOrchestrator<ModelDocument> delta)
						await foreach (var _ in delta.BackfillRolledOverIndicesAsync()) { }
					foreach (var (id, content) in docs)
						run.TryWrite(new ModelDocument { Id = id, Content = content }).Should().BeTrue();
					(await run.CompleteAsync(TimeSpan.FromSeconds(60))).Should().BeTrue($"run {i + 1} completed on the real cluster");

					var where = $"run {i + 1} of {kind}";
					run.Strategy.Should().Be(expected.Strategy, where);
					context.PrimaryRollover!.RolledOver.Should().Be(expected.PrimaryRolledOver, where);
					context.SecondaryRollover!.RolledOver.Should().Be(expected.SecondaryRolledOver, where);
				}

				var where2 = $"after run {i + 1} of {kind}";
				(await ContentAsync(real, prefix + "-primary-search")).Should().Equal(driver.Content(PrimaryRead), "primary " + where2);
				(await ContentAsync(real, prefix + "-secondary-search")).Should().Equal(driver.Content(SecondaryRead), "secondary " + where2);
				// the scripted hash upsert: a document that did not change keeps its last_updated, one that did gets the batch of the run
				(await UpdatedAsync(real, prefix + "-primary-search")).Should().Equal(
					model.DocsOf(PrimaryRead).ToDictionary(d => d.Key, d => d.Value["last_updated"]!.GetValue<DateTimeOffset>()).OrderBy(d => d.Key, StringComparer.Ordinal).ToDictionary(d => d.Key, d => d.Value),
					"last_updated of the primary " + where2);
				if (i == 3 && primaryVariants[3] == primaryVariants[2])
				{
					// the run before it was the third, one day before: that is what an unchanged document keeps
					var updated = await UpdatedAsync(real, prefix + "-primary-search");
					updated["a"].Should().Be(new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), "a document whose hash matches keeps its last_updated on a real cluster " + where2);
					updated["c"].Should().Be(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), "c was last written by the second run " + where2);
				}
				(await IndicesAsync(real, prefix + "-primary-search")).Should().HaveCount(1, where2);
				(await IndicesAsync(real, prefix + "-secondary-search")).Should().HaveCount(1, where2);
			}
		}
		finally
		{
			await CleanUpAsync(real, prefix);
		}
	}

	private static void Configure(ISyncOptions<ModelDocument> o, DateTimeOffset batch)
	{
		o.BatchTimestamp = batch;
		o.ConfigurePrimary = c => c.SerializerContext = ModelContext.Default;
		o.ConfigureSecondary = c => c.SerializerContext = ModelContext.Default;
	}

	private static async Task<SortedDictionary<string, string>> ContentAsync(ITransport t, string expression)
	{
		_ = await t.RequestAsync<StringResponse>(HttpMethod.POST, $"/{expression}/_refresh");
		var r = await t.RequestAsync<StringResponse>(HttpMethod.POST, $"/{expression}/_search", PostData.String("""{"size":100}"""));
		r.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(r.Body);
		var hits = JsonDocument.Parse(r.Body).RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray();
		return new SortedDictionary<string, string>(hits.ToDictionary(h => h.GetProperty("_id").GetString()!, h => h.GetProperty("_source").GetProperty("content").GetString()!), StringComparer.Ordinal);
	}

	private static async Task<Dictionary<string, DateTimeOffset>> UpdatedAsync(ITransport t, string expression)
	{
		var r = await t.RequestAsync<StringResponse>(HttpMethod.POST, $"/{expression}/_search", PostData.String("""{"size":100}"""));
		r.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(r.Body);
		return JsonDocument.Parse(r.Body).RootElement.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.OrderBy(h => h.GetProperty("_id").GetString(), StringComparer.Ordinal)
			.ToDictionary(h => h.GetProperty("_id").GetString()!, h => h.GetProperty("_source").GetProperty("last_updated").GetDateTimeOffset());
	}

	private static async Task<string[]> IndicesAsync(ITransport t, string alias)
	{
		var r = await t.RequestAsync<StringResponse>(HttpMethod.GET, $"/_alias/{alias}");
		r.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(r.Body);
		return JsonDocument.Parse(r.Body).RootElement.EnumerateObject().Select(p => p.Name).ToArray();
	}

	private static async Task CleanUpAsync(ITransport t, string prefix)
	{
		// serverless refuses a wildcard delete: list the indices and delete each by name
		var resolved = await t.RequestAsync<StringResponse>(HttpMethod.GET, $"/_resolve/index/{prefix}-*");
		if (resolved.ApiCallDetails.HasSuccessfulStatusCode)
			foreach (var index in JsonDocument.Parse(resolved.Body).RootElement.GetProperty("indices").EnumerateArray())
				_ = await t.RequestAsync<StringResponse>(HttpMethod.DELETE, $"/{index.GetProperty("name").GetString()}");
		foreach (var (kind, path) in new[] { ("index_templates", "_index_template"), ("component_templates", "_component_template") })
		{
			var r = await t.RequestAsync<StringResponse>(HttpMethod.GET, $"/{path}/{prefix}-*");
			if (!r.ApiCallDetails.HasSuccessfulStatusCode)
				continue;
			foreach (var item in JsonDocument.Parse(r.Body).RootElement.GetProperty(kind).EnumerateArray())
				_ = await t.RequestAsync<StringResponse>(HttpMethod.DELETE, $"/{path}/{item.GetProperty("name").GetString()}");
		}
	}
}
