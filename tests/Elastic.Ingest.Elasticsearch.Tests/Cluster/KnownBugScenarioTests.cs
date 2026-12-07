// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Helpers;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Transport;
using TUnit.Core;
using static Elastic.Ingest.Elasticsearch.Tests.Cluster.SyncDriver;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// The defects the scenarios found in the orchestrators and the bootstrap, each as a test of what is right. They pass while the defect
/// exists (<see cref="KnownBug"/>) and fail the day it is fixed, which is when the marker goes and the test stays as the regression test.
/// The label of a marker is the step of the plan that fixes it.
/// </summary>
public class KnownBugScenarioTests
{
	// a fix may either answer false or throw, what it must not do is answer true
	private static async Task NotCompleted(Func<Task<SyncOutcome>> run)
	{
		SyncOutcome outcome;
		try { outcome = await run(); }
		catch (Exception) { return; }
		outcome.Completed.Should().BeFalse("something the run had to do failed, so it did not complete");
	}

	// ---- A1: a task that completes with failures is a failed task --------------------------------------------------------------

	[Test]
	public async Task AReindexThatCompletesWithFailuresDoesNotCompleteTheSync()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Incremental);
		await d.RunAsync(Docs("a", "b"));
		c.TaskFails = r => r.Path.Contains("_reindex", StringComparison.Ordinal);

		await NotCompleted(() => d.RunAsync(Docs("b", "c")));
	}

	[Test]
	public async Task ADeleteByQueryThatCompletesWithFailuresDoesNotCompleteTheSync()
	{
		var c = new ModelCluster { TaskFails = r => r.Path.Contains("_delete_by_query", StringComparison.Ordinal) };
		var d = new SyncDriver(c, SyncKind.Incremental);

		await NotCompleted(() => d.RunAsync(Docs("a", "b")));
	}

	[Test]
	public async Task TheProgressOfADeleteByQueryThatFailedSaysSo()
	{
		var c = new ModelCluster { TaskFails = r => r.Path.Contains("_delete_by_query", StringComparison.Ordinal) };
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "docs-1", PostData.String("{}"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "docs-1/_bulk", PostData.String("{\"index\":{\"_id\":\"1\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n"));

		var progress = await new DeleteByQuery(c.Transport, new DeleteByQueryOptions
		{
			Index = "docs-1", QueryBody = """{"range":{"batch_index_date":{"lt":"2026-02-01T00:00:00+00:00"}}}"""
		}).RunAsync();

		progress.Error.Should().NotBeNullOrEmpty();
	}

	// ---- A2: the answers of the alias and refresh calls are read ---------------------------------------------------------------

	// Only the secondary's switch fails: a failed switch of the primary is followed by a delete by query on the alias that was never made,
	// which throws a 404 that hides the cause. Nothing follows the switch of the secondary, so there the failure is lost.
	[Test]
	public async Task AnAliasSwitchThatFailedDoesNotCompleteTheSync()
	{
		var c = new ModelCluster { Faults = r => r.Path == "_aliases" && r.Body.Contains("secondary", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
		var d = new SyncDriver(c, SyncKind.Incremental);

		await NotCompleted(() => d.RunAsync(Docs("a", "b")));
	}

	[Test]
	public async Task ARefreshThatFailedDoesNotCompleteTheSync()
	{
		var c = new ModelCluster { Faults = r => r.Path.EndsWith("_refresh", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
		var d = new SyncDriver(c, SyncKind.Incremental);

		await NotCompleted(() => d.RunAsync(Docs("a", "b")));
	}

	// ---- A3: serverless is detected ---------------------------------------------------------------------------------------------

	[Test]
	public async Task NoIlmPolicyIsPutOnServerless()
	{
		var c = new ModelCluster { Serverless = true };
		var tc = ModelScenario.Context("docs", "docs-search");
		var strategy = IngestStrategies.Index<ModelDocument>(tc, BootstrapPlans.IndexWithIlm("policy"));
		using var channel = new IngestChannel<ModelDocument>(new IngestChannelOptions<ModelDocument>(c.Transport, strategy, tc));

		await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

		c.Requests.Select(r => r.Path).Should().NotContain(p => p.StartsWith("_ilm", StringComparison.Ordinal));
	}

	// ---- A5: an older deployment must not overwrite a newer one's templates ---------------------------------------------------

	[Test]
	public async Task AnOlderDeploymentLeavesTheComponentTemplatesOfANewerOneAlone()
	{
		var c = new ModelCluster();
		var newer = ModelScenario.Context("docs", "docs-search", extraFields: ["from_v2"], mappingVersion: "2.0.0");
		var older = ModelScenario.Context("docs", "docs-search", extraFields: ["from_v1"], mappingVersion: "1.0.0");
		using (var pod2 = new IngestChannel<ModelDocument>(new IngestChannelOptions<ModelDocument>(c.Transport, newer, DateTimeOffset.UtcNow)))
			(await pod2.BootstrapElasticsearchAsync(BootstrapMethod.Failure)).Should().BeTrue();

		using (var pod1 = new IngestChannel<ModelDocument>(new IngestChannelOptions<ModelDocument>(c.Transport, older, DateTimeOffset.UtcNow)))
			await pod1.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

		c.TemplateMappingVersion("docs-template").Should().Be("2.0.0", "the index template is guarded");
		c.ComponentTemplateBody("docs-template-mappings").Should().Contain("from_v2").And.NotContain("from_v1", "the component templates are guarded too");
	}

	// ---- A6: decide on reuse before anything is written to an index that may be abandoned ------------------------------------

	[Test]
	public async Task AnIndexTheRunAbandonsIsNotPatchedFirst()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Incremental);
		await d.RunAsync(Docs("a"));
		var oldPrimary = c.IndicesOf(PrimaryRead).Single();

		await d.RunAsync(Docs("a"), primary: Primary(extraFields: ["added"]));

		c.PropertiesOf(oldPrimary)!.Keys.Should().NotContain("added", "the run moved to a new index, the old one must not take the new mapping");
	}

	[Test]
	public async Task AnAliasOverSeveralIndicesIsRefusedAtStart()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Incremental);
		await d.RunAsync(Docs("a"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "primary-2025.01.01.000000", PostData.String("{}"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "_aliases",
			PostData.String("""{"actions":[{"add":{"index":"primary-2025.01.01.000000","alias":"primary-latest"}}]}"""));

		var run = async () => await d.RunAsync(Docs("a"));

		await run.Should().ThrowAsync<InvalidOperationException>("two indices behind the write alias cannot be told apart");
	}

	// ---- A4: mapping conflicts are reported ------------------------------------------------------------------------------------

	[Test]
	public async Task AFieldWhoseTypeCannotBePatchedIsReportedByTheChannel()
	{
		var c = new ModelCluster();
		var tc = ModelScenario.Context("docs", "docs-search");
		using var channel = new IngestChannel<ModelDocument>(new IngestChannelOptions<ModelDocument>(c.Transport, tc, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
		// the index exists with `content` as a keyword, where the mapping wants text
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, channel.IndexName, PostData.String("{}"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, $"{channel.IndexName}/_mapping",
			PostData.String("""{"properties":{"content":{"type":"keyword"}}}"""));

		await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

		channel.MappingConflicts.Should().ContainSingle().Which.Should().Contain("content");
	}

	[Test]
	public async Task AReusedPrimaryIndexWithAFieldOfAnotherTypeMakesTheRunMoveToANewIndex()
	{
		var c = new ModelCluster();
		var d = new SyncDriver(c, SyncKind.Incremental);
		await d.RunAsync(Docs("a"));
		var old = c.IndicesOf(PrimaryRead).Single();
		// the index behind the write alias was made by someone else, outside the templates, but `content` is a keyword where the mapping wants text
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "foreign-primary-1", PostData.String("{}"));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "foreign-primary-1/_mapping",
			PostData.String("""{"properties":{"content":{"type":"keyword"}}}"""));
		await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "_aliases", PostData.String(
			"{\"actions\":[{\"remove\":{\"index\":\"" + old + "\",\"alias\":\"primary-latest\"}},{\"add\":{\"index\":\"foreign-primary-1\",\"alias\":\"primary-latest\"}}]}"));

		var run = await d.RunAsync(Docs("a"));

		run.Completed.Should().BeTrue();
		c.IndicesOf(PrimaryRead).Should().ContainSingle().Which.Should().NotBe("foreign-primary-1", "a mapping update cannot change a field type, only a new index can");
	}

	// ---- A7 --------------------------------------------------------------------------------------------------------------------

	[Test]
	public void ADataStreamTemplateStepNamesItselfThroughTheInterface()
	{
		IIngestStep step = new DataStreamTemplateStep();

		step.Name.Should().Be("DataStreamTemplate");
	}
}
