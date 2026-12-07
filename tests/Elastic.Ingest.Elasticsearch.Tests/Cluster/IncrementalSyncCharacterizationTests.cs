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
}
