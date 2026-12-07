// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// What <see cref="DeltaSyncOrchestrator{TEvent}"/> does to a cluster, run after run: it only ever adds and updates, so nothing is reaped,
/// and a primary that changed schema is first filled from the index it replaces. Written before the orchestrators are rebuilt from steps,
/// see <see cref="IncrementalSyncCharacterizationTests"/>.
/// </summary>
public class DeltaSyncCharacterizationTests
{
	private static SyncDriver Driver(out ModelCluster cluster)
	{
		cluster = new ModelCluster();
		return new SyncDriver(cluster, SyncKind.Delta);
	}

	[Test]
	public async Task TheFirstRunWritesBothIndicesAndPointsTheAliasesAtThem()
	{
		var d = Driver(out var c);

		var run = await d.RunAsync(Docs("a", "b"));

		run.Completed.Should().BeTrue();
		run.Strategy.Should().Be(IngestSyncStrategy.Multiplex);
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b");
		d.Content(SecondaryRead).Keys.Should().Equal("a", "b");
		c.IndicesOf(run.PrimaryWriteAlias).Should().Equal(c.IndicesOf(PrimaryRead));
	}

	[Test]
	public async Task ASecondRunKeepsEverythingTheFirstWroteAndAddsWhatIsNew()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));
		var primary = c.IndicesOf(PrimaryRead).Single();
		var secondary = c.IndicesOf(SecondaryRead).Single();

		var run = await d.RunAsync(Docs("b", "c"));

		run.Completed.Should().BeTrue();
		run.Strategy.Should().Be(IngestSyncStrategy.Reindex);
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c");
		d.Content(SecondaryRead).Keys.Should().Equal("a", "b", "c");
		c.IndicesOf(PrimaryRead).Should().Equal(primary);
		c.IndicesOf(SecondaryRead).Should().Equal(secondary);
		run.Progress.Select(p => p.Kind).Should().NotContain("delete-by-query", "a delta sync never deletes");
		run.Progress.Select(p => p.Label).Should().NotContain("reindex-deletes");
	}

	[Test]
	public async Task AChangedDocumentReachesTheSecondaryAndAnUnchangedOneIsLeftAlone()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a=one", "b=one"));
		var secondary = c.IndicesOf(SecondaryRead).Single();
		var untouched = c.DocsOf(secondary)["b"]["last_updated"]!.GetValue<DateTimeOffset>();

		await d.RunAsync(Docs("a=two", "b=one"));

		d.Content(PrimaryRead)["a"].Should().Be("two");
		d.Content(SecondaryRead)["a"].Should().Be("two", "the changed document was stamped with this run and is newer than the cutoff");
		c.DocsOf(secondary)["b"]["last_updated"]!.GetValue<DateTimeOffset>().Should().Be(untouched, "an unchanged document is not copied again");
	}

	[Test]
	public async Task ASchemaChangeOnThePrimaryFillsTheNewIndexFromTheOldOneBeforeAnythingIsWritten()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();

		var run = await d.RunAsync(Docs("c"), primary: Primary(extraFields: ["added"]));

		run.Completed.Should().BeTrue();
		run.PrimaryRolledOver.Should().BeTrue();
		run.Progress.Should().Contain(p => p.Kind == "backfill");
		var newPrimary = c.IndicesOf(PrimaryRead).Single();
		newPrimary.Should().NotBe(oldPrimary);
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c");
		d.Content(SecondaryRead).Keys.Should().Equal("a", "b", "c");
		c.IndexExists(oldPrimary).Should().BeTrue("the old index is not deleted");
		c.AliasesOf(oldPrimary).Should().BeEmpty("the aliases moved with the backfill");
	}

	[Test]
	public async Task WritesAreRefusedWhileABackfillIsPendingAndTheAliasMovesOnlyAfterIt()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();

		using var orchestrator = new DeltaSyncOrchestrator<ModelDocument>(c.Transport, Primary(extraFields: ["added"]), Secondary())
		{
			FixedBatchTimestamp = d.NextBatch,
			ConfigurePrimary = o => o.SerializerContext = ModelContext.Default,
			ConfigureSecondary = o => o.SerializerContext = ModelContext.Default,
		};
		var context = await orchestrator.StartAsync(BootstrapMethod.Failure);

		((Action)(() => orchestrator.TryWrite(new ModelDocument { Id = "c" }))).Should().Throw<InvalidOperationException>("the new index must be filled before it takes writes");
		c.IndicesOf(context.PrimaryWriteAlias).Should().ContainSingle().Which.Should().Be(oldPrimary, "nothing has moved before the backfill ran");

		await foreach (var _ in orchestrator.BackfillRolledOverIndicesAsync()) { }

		c.IndicesOf(context.PrimaryWriteAlias).Single().Should().NotBe(oldPrimary, "the backfill moves the write alias when it is done");
		c.IndicesOf(PrimaryRead).Should().ContainSingle().Which.Should().Be(oldPrimary, "readers stay on the old index until the run completes");
		orchestrator.TryWrite(new ModelDocument { Id = "c" }).Should().BeTrue("the backfill is done");
		(await orchestrator.CompleteAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
		c.IndicesOf(PrimaryRead).Single().Should().NotBe(oldPrimary, "completing moves the read alias");
	}

	[Test]
	public async Task ABackfillThatWasCancelledIsFoundAgainByTheNextStart()
	{
		var d = Driver(out var c);
		await d.RunAsync(Docs("a", "b"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();
		var changed = Primary(extraFields: ["added"]);

		using (var first = new DeltaSyncOrchestrator<ModelDocument>(c.Transport, changed, Secondary())
		{
			FixedBatchTimestamp = d.NextBatch,
			ConfigurePrimary = o => o.SerializerContext = ModelContext.Default,
			ConfigureSecondary = o => o.SerializerContext = ModelContext.Default,
		})
		{
			await first.StartAsync(BootstrapMethod.Failure);
			using var cancelled = new CancellationTokenSource();
			await cancelled.CancelAsync();
			var backfill = async () => { await foreach (var _ in first.BackfillRolledOverIndicesAsync(cancelled.Token)) { } };
			// the transport wraps the cancellation in an UnexpectedTransportException, so the caller finds it in the chain
			var thrown = (await backfill.Should().ThrowAsync<Exception>()).Which;
			for (var e = thrown; e is not null and not OperationCanceledException; e = e.InnerException)
				e.InnerException.Should().NotBeNull("the cancellation must be reachable from what the backfill throws");
		}
		c.IndicesOf(PrimaryRead).Should().ContainSingle().Which.Should().Be(oldPrimary, "a cancelled backfill moves no alias");

		var run = await d.RunAsync(Docs("c"), primary: changed);

		run.Completed.Should().BeTrue();
		d.Content(PrimaryRead).Keys.Should().Equal("a", "b", "c");
	}
}
