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
using Elastic.Transport;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>
/// The model cluster is the oracle of the orchestrator scenarios, so it is tested first: what it does with the requests the library sends,
/// using the library's own code to send them. Where Elasticsearch has a rule that matters to a scenario (an alias action is all or nothing, a
/// remove of an alias that is not there fails), the rule is a test here.
/// </summary>
public class ModelClusterTests
{
	private static async Task<StringResponse> Send(ModelCluster c, HttpMethod method, string path, string? body = null) =>
		await c.Transport.RequestAsync<StringResponse>(method, path, body is null ? null : PostData.String(body), cancellationToken: default);

	private static Task<StringResponse> Put(ModelCluster c, string path, string body = "{}") => Send(c, HttpMethod.PUT, path, body);

	[Test]
	public async Task TheTemplateMetaTheLibraryReadsIsWhatTheTemplateWasPutWith()
	{
		var c = new ModelCluster();
		(await TemplateMetadataHelper.FetchMetaAsync(c.Transport, "t")).Should().Be(TemplateMetadata.Empty, "there is no such template");

		_ = await Put(c, "_index_template/t", """{"index_patterns":["t-*"],"_meta":{"hash":"abc","mapping_version":"1.2.0"}}""");
		var meta = await TemplateMetadataHelper.FetchMetaAsync(c.Transport, "t");
		meta.Hash.Should().Be("abc");
		meta.MappingVersion.Should().Be("1.2.0");

		_ = await Put(c, "_index_template/u", """{"index_patterns":["u-*"],"_meta":{"hash":"only"}}""");
		var versionless = await TemplateMetadataHelper.FetchMetaAsync(c.Transport, "u");
		versionless.Hash.Should().Be("only");
		versionless.MappingVersion.Should().BeNull();
	}

	[Test]
	public async Task AnAliasActionThatFailsLeavesEveryAliasWhereItWas()
	{
		var c = new ModelCluster();
		_ = await Put(c, "a-1");
		_ = await Put(c, "a-2");
		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"add":{"index":"a-1","alias":"x"}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(200);

		// the remove works, the add of an index that does not exist does not: nothing of the request may have happened
		var failed = await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"remove":{"index":"a-*","alias":"x"}},{"add":{"index":"a-3","alias":"x"}}]}""");

		failed.ApiCallDetails.HttpStatusCode.Should().Be(404);
		c.IndicesOf("x").Should().Equal("a-1");
	}

	[Test]
	public async Task AnAliasMovesInOneStepFromTheOldIndexToTheNew()
	{
		var c = new ModelCluster();
		_ = await Put(c, "a-1");
		_ = await Put(c, "a-2");
		_ = await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"add":{"index":"a-1","alias":"x"}}]}""");

		var moved = await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"remove":{"index":"a-*","alias":"x"}},{"add":{"index":"a-2","alias":"x"}}]}""");

		moved.ApiCallDetails.HttpStatusCode.Should().Be(200);
		c.IndicesOf("x").Should().Equal("a-2");
		c.AliasesOf("a-1").Should().BeEmpty();
	}

	[Test]
	public async Task RemovingAnAliasThatIsNotThereFailsOnlyWhenMustExistIsTrue()
	{
		var c = new ModelCluster();
		_ = await Put(c, "a-1");

		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"remove":{"index":"a-*","alias":"x"}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(200);
		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"remove":{"index":"a-*","alias":"x","must_exist":false}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(200);
		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"remove":{"index":"a-*","alias":"x","must_exist":true}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(404);
	}

	[Test]
	public async Task AnAliasOverSeveralIndicesCannotBeWrittenTo()
	{
		var c = new ModelCluster();
		_ = await Put(c, "a-1");
		_ = await Put(c, "a-2");
		_ = await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"add":{"index":"a-*","alias":"x"}}]}""");

		var bulk = await Send(c, HttpMethod.POST, "x/_bulk", "{\"index\":{\"_id\":\"1\"}}\n{\"a\":1}\n");

		bulk.Body.Should().Contain("\"errors\":true");
		c.DocsOf("a-*").Should().BeEmpty();
	}

	[Test]
	public async Task TheScriptedHashUpsertTheChannelSendsCreatesKeepsAndReplaces()
	{
		var c = new ModelCluster();
		var tc = ModelScenario.Context("docs", "docs-search", contentHash: true);
		var batch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

		async Task Write(string content, DateTimeOffset lastUpdated)
		{
			var options = new IngestChannelOptions<ModelDocument>(c.Transport, tc, batch) { SerializerContext = ModelContext.Default };
			using var channel = new IngestChannel<ModelDocument>(options);
			(await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure)).Should().BeTrue();
			channel.TryWrite(new ModelDocument { Id = "1", Content = content, LastUpdated = lastUpdated }).Should().BeTrue();
			(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
		}

		await Write("one", batch);
		var index = c.IndicesOf("docs-*").Single();
		var created = c.DocsOf(index)["1"];
		created["content"]!.GetValue<string>().Should().Be("one");
		created["content_hash"]!.GetValue<string>().Should().NotBeNullOrEmpty("a created document carries the hash it was written with");

		// same content: the script keeps the stored document, whatever else is different in the one that was sent
		await Write("one", batch.AddDays(1));
		c.DocsOf(index)["1"]["last_updated"]!.GetValue<DateTimeOffset>().Should().Be(batch, "a hash match keeps the stored document");

		// other content: replaced
		await Write("two", batch.AddDays(2));
		c.DocsOf(index)["1"]["content"]!.GetValue<string>().Should().Be("two");
	}

	[Test]
	public async Task BootstrapPutsTemplatesWithTheHashAndTheFirstWriteCreatesTheIndexFromThem()
	{
		var c = new ModelCluster();
		var tc = ModelScenario.Context("docs", "docs-search", extraFields: ["extra"]);
		var options = new IngestChannelOptions<ModelDocument>(c.Transport, tc, DateTimeOffset.UtcNow) { SerializerContext = ModelContext.Default };
		using var channel = new IngestChannel<ModelDocument>(options);

		(await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure)).Should().BeTrue();

		c.TemplateHash("docs-template").Should().Be(channel.ChannelHash).And.NotBeNullOrEmpty();
		c.HasComponentTemplate("docs-template-mappings").Should().BeTrue();
		c.IndicesOf("docs-*").Should().BeEmpty("bootstrap creates templates, an index exists only when the first document is written");

		channel.TryWrite(new ModelDocument { Id = "1" }).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
		c.IndicesOf("docs-*").Should().ContainSingle().Which.Should().Be(channel.IndexName);
		c.Dump().Should().Contain("extra:keyword", "the index takes its mappings from the composed component templates");
	}

	[Test]
	public async Task AReindexWithTheDeleteScriptDeletesTheIdsItReadsFromTheDestination()
	{
		var c = new ModelCluster();
		_ = await Put(c, "src");
		_ = await Put(c, "dst");
		await Send(c, HttpMethod.POST, "src/_bulk", "{\"index\":{\"_id\":\"old\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n{\"index\":{\"_id\":\"new\"}}\n{\"batch_index_date\":\"2026-02-01T00:00:00+00:00\"}\n");
		await Send(c, HttpMethod.POST, "dst/_bulk", "{\"index\":{\"_id\":\"old\"}}\n{\"x\":1}\n{\"index\":{\"_id\":\"new\"}}\n{\"x\":1}\n{\"index\":{\"_id\":\"unrelated\"}}\n{\"x\":1}\n");

		var body = """
			{"source":{"index":"src","query":{"range":{"batch_index_date":{"lt":"2026-02-01T00:00:00+00:00"}}}},
			 "dest":{"index":"dst","op_type":"index"},"script":{"source":"ctx.op = 'delete'","lang":"painless"}}
			""";
		var progress = await new ServerReindex(c.Transport, new ServerReindexOptions { Source = "src", Destination = "dst", Body = body }).RunAsync();

		progress.Error.Should().BeNull();
		progress.Deleted.Should().Be(1);
		c.DocsOf("dst").Keys.Should().Equal("new", "unrelated");
		c.DocsOf("src").Keys.Should().Equal("new", "old");
	}

	[Test]
	public async Task AReindexUpdatesCopiesOnlyWhatTheQueryMatches()
	{
		var c = new ModelCluster();
		_ = await Put(c, "src");
		await Send(c, HttpMethod.POST, "src/_bulk", "{\"index\":{\"_id\":\"1\"}}\n{\"last_updated\":\"2026-01-01T00:00:00+00:00\"}\n{\"index\":{\"_id\":\"2\"}}\n{\"last_updated\":\"2026-03-01T00:00:00+00:00\"}\n");

		var progress = await new ServerReindex(c.Transport, new ServerReindexOptions
		{
			Source = "src", Destination = "dst", Query = """{"range":{"last_updated":{"gt":"2026-02-01T00:00:00+00:00"}}}"""
		}).RunAsync();

		progress.Created.Should().Be(1);
		c.DocsOf("dst").Keys.Should().Equal("2");
	}

	[Test]
	public async Task TheMaxAggregationAnswersTheLatestBatchDateOrNothing()
	{
		var c = new ModelCluster();
		_ = await Put(c, "docs-1");
		var query = """{"size":0,"aggs":{"max_batch":{"max":{"field":"batch_index_date"}}}}""";
		(await Send(c, HttpMethod.POST, "docs-1/_search", query)).Body.Should().NotContain("value_as_string", "there is no document to take a maximum of");

		await Send(c, HttpMethod.POST, "docs-1/_bulk", "{\"index\":{\"_id\":\"1\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n{\"index\":{\"_id\":\"2\"}}\n{\"batch_index_date\":\"2026-02-01T00:00:00+00:00\"}\n");
		(await Send(c, HttpMethod.POST, "docs-1/_search", query)).Body.Should().Contain("2026-02-01T00:00:00");
	}

	[Test]
	public async Task ADeleteByQueryDeletesWhatTheRangeMatches()
	{
		var c = new ModelCluster();
		_ = await Put(c, "docs-1");
		await Send(c, HttpMethod.POST, "docs-1/_bulk", "{\"index\":{\"_id\":\"old\"}}\n{\"batch_index_date\":\"2026-01-01T00:00:00+00:00\"}\n{\"index\":{\"_id\":\"new\"}}\n{\"batch_index_date\":\"2026-02-01T00:00:00+00:00\"}\n");

		var progress = await new DeleteByQuery(c.Transport, new DeleteByQueryOptions
		{
			Index = "docs-1", QueryBody = """{"range":{"batch_index_date":{"lt":"2026-02-01T00:00:00+00:00"}}}"""
		}).RunAsync();

		progress.Deleted.Should().Be(1);
		c.DocsOf("docs-1").Keys.Should().Equal("new");
	}

	[Test]
	public async Task AReindexThatCompletesWithFailuresReportsThemAndChangesNothing()
	{
		var c = new ModelCluster { TaskFails = r => r.Path.Contains("_reindex", StringComparison.Ordinal) };
		_ = await Put(c, "src");
		await Send(c, HttpMethod.POST, "src/_bulk", "{\"index\":{\"_id\":\"1\"}}\n{\"a\":1}\n");

		var progress = await new ServerReindex(c.Transport, new ServerReindexOptions { Source = "src", Destination = "dst" }).RunAsync();

		progress.Error.Should().NotBeNullOrEmpty();
		progress.Failures.Should().NotBeEmpty();
		c.IndexExists("dst").Should().BeFalse();
	}

	[Test]
	public async Task TheReindexManagementApiFallsBackToTheTaskApiWhenItIsNotThere()
	{
		var c = new ModelCluster { ReindexManagementApi = false };
		_ = await Put(c, "src");
		await Send(c, HttpMethod.POST, "src/_bulk", "{\"index\":{\"_id\":\"1\"}}\n{\"a\":1}\n");

		var progress = await new ServerReindex(c.Transport, new ServerReindexOptions { Source = "src", Destination = "dst" }).RunAsync();

		progress.Created.Should().Be(1);
		c.Requests.Select(r => r.Path).Should().Contain(p => p.StartsWith("_reindex/", StringComparison.Ordinal)).And.Contain(p => p.StartsWith("_tasks/", StringComparison.Ordinal));
	}

	[Test]
	public async Task AFaultOfStatusHasNoEffectAndALostAnswerHasTheEffect()
	{
		var c = new ModelCluster();
		_ = await Put(c, "a-1");

		c.Faults = r => r.Path == "_aliases" ? new ModelFault.Status(500) : null;
		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"add":{"index":"a-1","alias":"x"}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(500);
		c.IndicesOf("x").Should().BeEmpty("the request failed before it did anything");

		c.Faults = r => r.Path == "_aliases" ? new ModelFault.LostAnswer() : null;
		(await Send(c, HttpMethod.POST, "_aliases", """{"actions":[{"add":{"index":"a-1","alias":"x"}}]}""")).ApiCallDetails.HttpStatusCode.Should().Be(503);
		c.IndicesOf("x").Should().ContainSingle().Which.Should().Be("a-1", "the server did the work and the answer was lost");
	}

	[Test]
	public async Task ARequestTheModelDoesNotKnowIsRefusedLoudly()
	{
		var c = new ModelCluster();

		var send = async () => await Send(c, HttpMethod.POST, "_snapshot/never/modelled");

		var thrown = (await send.Should().ThrowAsync<Exception>()).Which;
		for (var e = thrown; e is not null && e is not NotSupportedException; e = e.InnerException)
			e.InnerException.Should().NotBeNull("the refusal must be reachable from what the transport throws");
	}
}
