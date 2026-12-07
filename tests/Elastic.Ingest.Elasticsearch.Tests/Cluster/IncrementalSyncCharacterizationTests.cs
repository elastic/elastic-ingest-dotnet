// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// What <see cref="IncrementalSyncOrchestrator{TEvent}"/> does to a cluster, run after run, written down before the orchestrators are
/// rebuilt from steps. These are the tests the rebuilt orchestrator has to pass without being touched: a refactor keeps behaviour
/// identical. Where the behaviour is a defect, the test asserts what is right and is marked with <see cref="KnownBug"/> until the fix.
/// </summary>
public class IncrementalSyncCharacterizationTests
{
	private static SyncDriver Driver(out ModelCluster cluster)
	{
		cluster = new ModelCluster();
		return new SyncDriver(cluster, SyncKind.Incremental);
	}

	[Test]
	public async Task TheFirstRunWritesBothIndicesAndPointsTheAliasesAtThem()
	{
		var d = Driver(out var c);

		var run = await d.RunAsync(Docs("a", "b", "c"));

		run.Completed.Should().BeTrue();
		run.Strategy.Should().Be(IngestSyncStrategy.Multiplex, "nothing exists yet, so both indices are written directly");
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c");
		d.Content(SecondaryRead).Keys.Should().Equal("a", "b", "c");
		c.IndicesOf(PrimaryRead).Should().ContainSingle();
		c.IndicesOf(SecondaryRead).Should().ContainSingle();
		c.IndicesOf(run.PrimaryWriteAlias).Should().Equal(c.IndicesOf(PrimaryRead), "the write alias and the read alias point at the same index");
	}

	[Test]
	public async Task ASecondRunWithTheSameSchemaReindexesAndTheDocumentsItDidNotSendAreGone()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b", "c"));

		var run = await d.RunAsync(Docs("b", "c", "d"));

		run.Completed.Should().BeTrue();
		run.Strategy.Should().Be(IngestSyncStrategy.Reindex);
		d.Content(PrimaryRead).Keys.Should().Equal("b", "c", "d");
		// the secondary lost the document the run did not send
		d.Content(SecondaryRead).Keys.Should().Equal("b", "c", "d");
		c.IndicesOf(PrimaryRead).Should().ContainSingle("the primary index is reused while its template hash is the same");
	}

	[Test]
	public async Task ASchemaChangeOnThePrimaryMakesANewPrimaryIndexAndTheSecondaryIsStillReindexed()
	{
		var d = Driver(out var c);
		var first = await d.RunAsync(Docs("a", "b"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();

		var run = await d.RunAsync(Docs("b", "c"), primary: Primary(extraFields: ["added"]));

		run.Completed.Should().BeTrue();
		run.PrimaryRolledOver.Should().BeTrue();
		run.SecondaryRolledOver.Should().BeFalse();
		run.Strategy.Should().Be(IngestSyncStrategy.Reindex, "a secondary that exists and did not change is reindexed, whatever the primary did");
		c.IndicesOf(PrimaryRead).Should().ContainSingle().Which.Should().NotBe(oldPrimary, "the primary moved to an index made from the new template");
		c.IndexExists(oldPrimary).Should().BeTrue("the old index is left behind, nothing deletes it");
		d.Content(PrimaryRead).Keys.Should().Equal("b", "c");
		first.Completed.Should().BeTrue();
	}

	[Test]
	public async Task ASchemaChangeOnThePrimaryDoesNotLeaveDocumentsTheRunDidNotSendInTheSecondary()
	{
		var d = Driver(out _);
		await d.RunAsync(Docs("a", "b"));

		await d.RunAsync(Docs("b", "c"), primary: Primary(extraFields: ["added"]));

		d.Content(SecondaryRead).Keys.Should().Equal("b", "c");
	}

	[Test]
	public async Task ASchemaChangeOnTheSecondaryMakesANewSecondaryIndexWrittenDirectly()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));
		var oldSecondary = c.IndicesOf(SecondaryRead).Single();

		var run = await d.RunAsync(Docs("b", "c"), secondary: Secondary(extraFields: ["added"]));

		run.Completed.Should().BeTrue();
		run.SecondaryRolledOver.Should().BeTrue();
		run.Strategy.Should().Be(IngestSyncStrategy.Multiplex, "a secondary that must be built fresh is written directly");
		c.IndicesOf(SecondaryRead).Should().ContainSingle().Which.Should().NotBe(oldSecondary);
		d.Content(SecondaryRead).Keys.Should().Equal("b", "c");
		d.Content(PrimaryRead).Keys.Should().Equal("b", "c");
	}

	[Test]
	public async Task ForceReindexReplacesTheStoredDocumentsWhoseHashMatches()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a=one"));
		var primary = c.IndicesOf(PrimaryRead).Single();
		var storedUpdated = c.DocsOf(primary)["a"]["last_updated"]!.GetValue<System.DateTimeOffset>();

		// same content, so the hash matches: without ForceReindex only the batch date moves
		await d.RunAsync(Docs("a=one"));
		var kept = c.DocsOf(primary)["a"];
		kept["last_updated"]!.GetValue<System.DateTimeOffset>().Should().Be(storedUpdated, "a hash match leaves the document, only batch_index_date moves");
		kept["batch_index_date"]!.GetValue<System.DateTimeOffset>().Should().BeAfter(storedUpdated);

		await d.RunAsync(Docs("a=one"), forceReindex: true);
		c.DocsOf(primary)["a"]["last_updated"]!.GetValue<System.DateTimeOffset>().Should().BeAfter(storedUpdated, "ForceReindex replaces the document although its hash matches");
	}

	[Test]
	public async Task ARunThatWritesNothingEmptiesBothIndices()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));

		var run = await d.RunAsync(Docs());

		run.Completed.Should().BeTrue();
		d.Content(PrimaryRead).Should().BeEmpty("every document is older than this run");
		d.Content(SecondaryRead).Should().BeEmpty();
	}

	// ---- SM6: a completion that changed the cluster resumes where it stopped ------------------------------------------------------

	[Test]
	public async Task ACompletionThatFailedAfterItChangedTheClusterResumesWithoutRepeatingFinishedSteps()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b", "c"));
		using var orchestrator = new IncrementalSyncOrchestrator<ModelDocument>(c.Transport, Primary(), Secondary())
		{
			FixedBatchTimestamp = d.NextBatch,
			ConfigurePrimary = o => o.SerializerContext = ModelContext.Default,
			ConfigureSecondary = o => o.SerializerContext = ModelContext.Default,
		};
		await orchestrator.StartAsync(BootstrapMethod.Failure);
		foreach (var doc in Docs("b", "c", "d"))
			orchestrator.TryWrite(new ModelDocument { Id = doc.Id, Content = doc.Content });
		var before = c.Requests.Count;
		// the cleanup of the primary comes after both reindexes: it fails once
		var failed = false;
		c.Faults = r => !failed && r.Method == "POST" && r.Path.EndsWith("_delete_by_query", System.StringComparison.Ordinal) ? Fail() : null;
		ModelFault Fail() { failed = true; return new ModelFault.Status(500); }

		var first = async () => await orchestrator.CompleteAsync(System.TimeSpan.FromSeconds(30));
		await first.Should().ThrowAsync<System.Exception>();

		var write = () => orchestrator.TryWrite(new ModelDocument { Id = "e", Content = "e" });
		write.Should().Throw<System.InvalidOperationException>("the completion changed the cluster, so the run can no longer take documents");

		(await orchestrator.CompleteAsync(System.TimeSpan.FromSeconds(30))).Should().BeTrue();

		var reindexes = c.Requests.Skip(before).Count(r => r.Method == "POST" && r.Path == "_reindex");
		reindexes.Should().Be(2, "the reindex of the updates and the reindex of the deletes ran once each, the resume did not repeat them");
		d.Content(PrimaryRead).Keys.Should().Equal("b", "c", "d");
		d.Content(SecondaryRead).Keys.Should().Equal("b", "c", "d");
	}
}
