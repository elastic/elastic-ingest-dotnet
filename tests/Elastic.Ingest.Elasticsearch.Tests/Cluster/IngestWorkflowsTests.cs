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

	[Test]
	public async Task TheOptionsOfTheCallbackReachTheRun()
	{
		var c = new ModelCluster();
		var decisions = new System.Collections.Generic.List<string>();
		var configured = new System.Collections.Generic.List<string>();
		using var run = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o =>
		{
			o.OnRolloverDecision = d => decisions.Add(d.Label);
			o.ConfigurePrimary = _ => configured.Add("primary");
			o.ConfigureSecondary = _ => configured.Add("secondary");
		});
		_ = await run.StartAsync(BootstrapMethod.Failure);
		decisions.Should().BeEquivalentTo(["primary", "secondary"]);
		configured.Should().BeEquivalentTo(["primary", "secondary"]);
	}

	[Test]
	public void TheDeltaPresetOffersTheBackfill()
	{
		var c = new ModelCluster();
		using var run = IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary(), o => o.ConfigurePrimary = _ => { });
		run.Should().BeAssignableTo<IDeltaSyncOrchestrator<ModelDocument>>();
	}

	[Test]
	public void TheFieldNamesOfTheContextSurviveTheOptionsUnlessTheyAreSet()
	{
		var c = new ModelCluster();
		var primary = Primary() with { BatchIndexDateFieldName = "my_batch", LastUpdatedFieldName = "my_updated" };

		using var incremental = (IncrementalSyncOrchestrator<ModelDocument>)IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, primary, Secondary());
		incremental.BatchIndexDateField.Should().Be("my_batch");
		incremental.LastUpdatedField.Should().Be("my_updated");

		using var delta = (DeltaSyncOrchestrator<ModelDocument>)IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, primary, Secondary());
		delta.BatchIndexDateField.Should().Be("my_batch");
		delta.LastUpdatedField.Should().Be("my_updated");

		using var set = (IncrementalSyncOrchestrator<ModelDocument>)IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, primary, Secondary(), o => o.BatchIndexDateField = "explicit");
		set.BatchIndexDateField.Should().Be("explicit");
		set.LastUpdatedField.Should().Be("my_updated");

		using var plain = (IncrementalSyncOrchestrator<ModelDocument>)IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary() with { BatchIndexDateFieldName = null, LastUpdatedFieldName = null }, Secondary());
		plain.BatchIndexDateField.Should().Be("batch_index_date");
		plain.LastUpdatedField.Should().Be("last_updated");
	}

	[Test]
	public void TheBatchTimestampIsPinnedByTheOptionAndTheTimeOfCreationOtherwise()
	{
		var c = new ModelCluster();
		var pinned = new System.DateTimeOffset(2030, 5, 6, 7, 8, 9, System.TimeSpan.Zero);

		using var incremental = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary(), o => o.BatchTimestamp = pinned);
		using var delta = IngestWorkflows.DeltaSync<ModelDocument>(c.Transport, Primary(), Secondary(), o => o.BatchTimestamp = pinned);
		incremental.BatchTimestamp.Should().Be(pinned);
		delta.BatchTimestamp.Should().Be(pinned);

		var before = System.DateTimeOffset.UtcNow;
		using var unpinned = IngestWorkflows.IncrementalSync<ModelDocument>(c.Transport, Primary(), Secondary());
		unpinned.BatchTimestamp.Should().BeOnOrAfter(before).And.BeOnOrBefore(System.DateTimeOffset.UtcNow);
	}
}
