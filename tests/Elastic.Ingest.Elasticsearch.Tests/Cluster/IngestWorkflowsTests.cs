// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

public class IngestWorkflowsTests
{
	[Test]
	public void ThePresetsAreTheOrchestratorsOfTheirKind()
	{
		var c = new ModelCluster();
		using var incremental = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary());
		using var delta = IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary());
		incremental.Should().BeOfType<IncrementalSyncOrchestrator<ModelDocument>>();
		delta.Should().BeOfType<DeltaSyncOrchestrator<ModelDocument>>();
	}

	[Test]
	public async Task AnIncrementalPresetRunsToCompletion()
	{
		var c = new ModelCluster();
		using var run = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary());
		_ = await run.StartAsync(BootstrapMethod.Failure);
		foreach (var id in new[] { "a", "b" })
			run.TryWrite(new ModelDocument { Id = id, Content = id }).Should().BeTrue();
		(await run.CompleteAsync()).Should().BeTrue();
		new SyncDriver(c, SyncKind.Incremental).Content(PrimaryRead).Keys.Should().Equal("a", "b");
		new SyncDriver(c, SyncKind.Incremental).Content(SecondaryRead).Keys.Should().Equal("a", "b");
	}

	[Test]
	public async Task ADeltaPresetRunsToCompletion()
	{
		var c = new ModelCluster();
		using var run = IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary());
		_ = await run.StartAsync(BootstrapMethod.Failure);
		run.TryWrite(new ModelDocument { Id = "a", Content = "a" }).Should().BeTrue();
		(await run.CompleteAsync()).Should().BeTrue();
		new SyncDriver(c, SyncKind.Delta).Content(SecondaryRead).Keys.Should().Equal("a");
	}
}
