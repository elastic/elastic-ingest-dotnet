// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Ingest.Elasticsearch.Tests.Bulk;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

public class ClientReindexTests
{
	private static string Hit(string timestamp, int sort) => "{\"_source\":{\"Timestamp\":\"" + timestamp + "\"},\"sort\":[" + sort + "]}";

	private static string Page(params string[] hits) =>
		"{\"pit_id\":\"pit-1\",\"hits\":{\"total\":{\"value\":3},\"hits\":[" + string.Join(",", hits) + "]}}";

	/// <summary>Opens a PIT, answers the pages in order, accepts every bulk item.</summary>
	private static ScriptedTransport Cluster(params string[] pages)
	{
		var searches = 0;
		return new ScriptedTransport((_, r) =>
		{
			if (r.Path.EndsWith("/_pit", StringComparison.Ordinal) && r.Path != "/_pit")
				return ScriptedResponse.Raw("""{"id":"pit-1"}""");
			if (r.Path == "/_pit")
				return ScriptedResponse.Raw("""{"succeeded":true}""");
			if (r.Path == "/_search")
				return ScriptedResponse.Raw(pages[Math.Min(searches++, pages.Length - 1)]);
			return ScriptedResponse.Items(Enumerable.Repeat(201, ScriptedTransport.CountOperations(r)).ToArray());
		});
	}

	private static async Task<List<ClientReindexProgress>> Run(ScriptedTransport cluster, Func<TestDocument, TestDocument> transform = null)
	{
		using var channel = new IngestChannel<TestDocument>(
			new IngestChannelOptions<TestDocument>(cluster.Transport, TestSetup.IndexContext<TestDocument>("destination")));
		var reindex = new ClientReindex<TestDocument>(new ClientReindexOptions<TestDocument>
		{
			Source = new PointInTimeSearchOptions { Index = "source", Size = 2 },
			Destination = channel,
			Transform = transform
		});
		var progress = new List<ClientReindexProgress>();
		await foreach (var p in reindex.RunAsync())
			progress.Add(p);
		return progress;
	}

	[Test]
	public async Task EveryPageIsWrittenAndTheLastProgressIsCompleted()
	{
		var cluster = Cluster(
			Page(Hit("2026-01-01T00:00:00Z", 1), Hit("2026-01-02T00:00:00Z", 2)),
			Page(Hit("2026-01-03T00:00:00Z", 3)));

		var progress = await Run(cluster);

		progress.Select(p => (p.DocumentsRead, p.DocumentsWritten, p.IsCompleted))
			.Should().Equal((2, 2, false), (3, 3, false), (3, 3, true));
		cluster.Requests.Count(r => r.Path == "/_search").Should().Be(2);
		cluster.Requests.Where(r => r.Path.EndsWith("/_bulk", StringComparison.Ordinal)).Sum(ScriptedTransport.CountOperations).Should().Be(3);
	}

	[Test]
	public async Task TheSecondSearchContinuesAfterTheSortValuesOfTheLastHit()
	{
		var cluster = Cluster(
			Page(Hit("2026-01-01T00:00:00Z", 1), Hit("2026-01-02T00:00:00Z", 2)),
			Page(Hit("2026-01-03T00:00:00Z", 3)));

		await Run(cluster);

		var searches = cluster.Requests.Where(r => r.Path == "/_search").ToArray();
		searches[0].BodyText.Should().NotContain("search_after");
		searches[1].BodyText.Should().Contain("search_after").And.Contain("[2]");
	}

	[Test]
	public async Task TheTransformIsAppliedBeforeTheDocumentsAreWritten()
	{
		var cluster = Cluster(Page(Hit("2026-01-01T00:00:00Z", 1)));

		await Run(cluster, d => new TestDocument { Timestamp = new DateTimeOffset(2030, 5, 5, 0, 0, 0, TimeSpan.Zero) });

		var bulk = cluster.Requests.Single(r => r.Path.EndsWith("/_bulk", StringComparison.Ordinal));
		bulk.BodyText.Should().Contain("2030-05-05").And.NotContain("2026-01-01");
	}

	[Test]
	public async Task ThePointInTimeIsClosedWhenTheSearchFails()
	{
		var cluster = new ScriptedTransport((_, r) =>
			r.Path == "/_search" ? ScriptedResponse.Http(500)
			: r.Path == "/_pit" ? ScriptedResponse.Raw("{}")
			: ScriptedResponse.Raw("""{"id":"pit-1"}"""));

		var act = async () => await Run(cluster);

		await act.Should().ThrowAsync<Exception>();
		cluster.Requests.Should().Contain(r => r.Path == "/_pit");
	}
}
