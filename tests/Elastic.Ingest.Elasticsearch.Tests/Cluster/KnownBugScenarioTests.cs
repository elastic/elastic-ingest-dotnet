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
using Elastic.Ingest.Elasticsearch.Strategies.BootstrapSteps;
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
	public async Task AReindexThatCompletesWithFailuresDoesNotCompleteTheSync() =>
		await KnownBug.Expect("A1", "the failures of a _reindex task are only forwarded to the progress callback", async () =>
		{
			var c = new ModelCluster();
			var d = new SyncDriver(c, SyncKind.Incremental);
			await d.RunAsync(Docs("a", "b"));
			c.TaskFails = r => r.Path.Contains("_reindex", StringComparison.Ordinal);

			await NotCompleted(() => d.RunAsync(Docs("b", "c")));
		});

	[Test]
	public async Task ADeleteByQueryThatCompletesWithFailuresDoesNotCompleteTheSync() =>
		await KnownBug.Expect("A1", "the failures of a _delete_by_query task are only forwarded to the progress callback", async () =>
		{
			var c = new ModelCluster { TaskFails = r => r.Path.Contains("_delete_by_query", StringComparison.Ordinal) };
			var d = new SyncDriver(c, SyncKind.Incremental);

			await NotCompleted(() => d.RunAsync(Docs("a", "b")));
		});

	[Test]
	public async Task TheProgressOfADeleteByQueryThatFailedSaysSo() =>
		await KnownBug.Expect("A1", "DeleteByQuery reads response.failures, which is an array, as a string", async () =>
		{
			var c = new ModelCluster { TaskFails = r => r.Path.Contains("_delete_by_query", StringComparison.Ordinal) };
			await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "docs-1", PostData.String("{}"));
			await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "docs-1/_bulk", PostData.String("{\"index\":{\"_id\":\"1\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n"));

			var progress = await new DeleteByQuery(c.Transport, new DeleteByQueryOptions
			{
				Index = "docs-1", QueryBody = """{"range":{"batch_index_date":{"lt":"2026-02-01T00:00:00+00:00"}}}"""
			}).RunAsync();

			progress.Error.Should().NotBeNullOrEmpty();
		});

	// ---- A2: the answers of the alias and refresh calls are read ---------------------------------------------------------------

	// Only the secondary's switch fails: a failed switch of the primary is followed by a delete by query on the alias that was never made,
	// which throws a 404 that hides the cause. Nothing follows the switch of the secondary, so there the failure is lost.
	[Test]
	public async Task AnAliasSwitchThatFailedDoesNotCompleteTheSync() =>
		await KnownBug.Expect("A2", "the result of ApplyAliasesAsync is ignored", async () =>
		{
			var c = new ModelCluster { Faults = r => r.Path == "_aliases" && r.Body.Contains("secondary", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
			var d = new SyncDriver(c, SyncKind.Incremental);

			await NotCompleted(() => d.RunAsync(Docs("a", "b")));
		});

	[Test]
	public async Task ARefreshThatFailedDoesNotCompleteTheSync() =>
		await KnownBug.Expect("A2", "the result of RefreshAsync is ignored", async () =>
		{
			var c = new ModelCluster { Faults = r => r.Path.EndsWith("_refresh", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
			var d = new SyncDriver(c, SyncKind.Incremental);

			await NotCompleted(() => d.RunAsync(Docs("a", "b")));
		});

	// ---- A3: serverless is detected ---------------------------------------------------------------------------------------------

	[Test]
	public async Task NoIlmPolicyIsPutOnServerless() =>
		await KnownBug.Expect("A3", "BootstrapContext.IsServerless is never set, so the ILM step always runs", async () =>
		{
			var c = new ModelCluster { Serverless = true };
			var tc = ModelScenario.Context("docs", "docs-search");
			var strategy = IngestStrategies.Index<ModelDocument>(tc, BootstrapStrategies.IndexWithIlm("policy"));
			using var channel = new IngestChannel<ModelDocument>(new IngestChannelOptions<ModelDocument>(c.Transport, strategy, tc));

			await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

			c.Requests.Select(r => r.Path).Should().NotContain(p => p.StartsWith("_ilm", StringComparison.Ordinal));
		});

	// ---- A5: an older deployment must not overwrite a newer one's templates ---------------------------------------------------

	[Test]
	public async Task AnOlderDeploymentLeavesTheComponentTemplatesOfANewerOneAlone() =>
		await KnownBug.Expect("A5", "the mapping_version guard is checked after the component templates were put", async () =>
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
		});

	// ---- A6: decide on reuse before anything is written to an index that may be abandoned ------------------------------------

	[Test]
	public async Task AnIndexTheRunAbandonsIsNotPatchedFirst() =>
		await KnownBug.Expect("A6", "the primary is bootstrapped against the index it reuses before the hash says it cannot be reused", async () =>
		{
			var c = new ModelCluster();
			var d = new SyncDriver(c, SyncKind.Incremental);
			await d.RunAsync(Docs("a"));
			var oldPrimary = c.IndicesOf(PrimaryRead).Single();

			await d.RunAsync(Docs("a"), primary: Primary(extraFields: ["added"]));

			c.PropertiesOf(oldPrimary)!.Keys.Should().NotContain("added", "the run moved to a new index, the old one must not take the new mapping");
		});

	[Test]
	public async Task AnAliasOverSeveralIndicesIsRefusedAtStart() =>
		await KnownBug.Expect("A6", "_cat/aliases of an alias over several indices becomes one newline joined index name", async () =>
		{
			var c = new ModelCluster();
			var d = new SyncDriver(c, SyncKind.Incremental);
			await d.RunAsync(Docs("a"));
			await c.Transport.RequestAsync<StringResponse>(HttpMethod.PUT, "primary-2025.01.01.000000", PostData.String("{}"));
			await c.Transport.RequestAsync<StringResponse>(HttpMethod.POST, "_aliases",
				PostData.String("""{"actions":[{"add":{"index":"primary-2025.01.01.000000","alias":"primary-latest"}}]}"""));

			var run = async () => await d.RunAsync(Docs("a"));

			await run.Should().ThrowAsync<InvalidOperationException>("two indices behind the write alias cannot be told apart");
		});

	// ---- A7 --------------------------------------------------------------------------------------------------------------------

	[Test]
	public async Task ADataStreamTemplateStepNamesItselfThroughTheInterface() =>
		await KnownBug.Expect("A7", "DataStreamTemplateStep.Name hides the name of IndexTemplateStep and does not override it", () =>
		{
			IBootstrapStep step = new DataStreamTemplateStep();

			step.Name.Should().Be("DataStreamTemplate");
			return Task.CompletedTask;
		});
}
