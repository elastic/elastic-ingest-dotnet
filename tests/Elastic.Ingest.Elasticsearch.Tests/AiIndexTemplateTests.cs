// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Transport;
using Elastic.Mapping;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

public class AiIndexTemplateTests
{
	private sealed class IndexStep : IndexTemplateStep
	{
		public string Body(BootstrapInputs inputs) => BuildIndexTemplateBody(inputs, "abc123");
	}

	private sealed class DataStreamStep : DataStreamTemplateStep
	{
		public string Body(BootstrapInputs inputs) => BuildIndexTemplateBody(inputs, "abc123");
	}

	private sealed class RecordingStep : BootstrapStep
	{
		public BootstrapInputs Inputs { get; private set; }

		public override string Name => "Recording";

		public override Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
		{
			Inputs = context.Get(BootstrapKeys.Inputs);
			return Task.FromResult(StepOutcome.Succeeded());
		}
	}

	private static BootstrapInputs Context(bool aiIndex) =>
		new()
		{
			TemplateName = "docs-template",
			TemplateWildcard = "docs*",
			DataStreamType = "logs",
			AiIndex = aiIndex
		};

	private static string[] ComposedOf(string body) =>
		JsonNode.Parse(body)!["composed_of"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

	[Test]
	public void IndexTemplateAiIndexPutsTheAiIndexComponentsAroundTheGeneratedOnes()
	{
		var body = new IndexStep().Body(Context(aiIndex: true));

		ComposedOf(body).Should().Equal(
			"ai-index@mappings", "docs-template-mappings", "docs-template-settings", "ai-index@custom");
	}

	[Test]
	public void IndexTemplateAiIndexOutranksElasticsearchsOwnAiIndexTemplate()
	{
		var node = JsonNode.Parse(new IndexStep().Body(Context(aiIndex: true)))!;

		node["priority"]!.GetValue<int>().Should().Be(501, "Elasticsearch's ai-index-idx-* templates use 500");
	}

	[Test]
	public void IndexTemplateAiIndexToleratesMissingAiIndexComponents()
	{
		var node = JsonNode.Parse(new IndexStep().Body(Context(aiIndex: true)))!;

		node["ignore_missing_component_templates"]!.AsArray().Select(n => n!.GetValue<string>())
			.Should().BeEquivalentTo("ai-index@mappings", "ai-index@custom");
	}

	[Test]
	public void IndexTemplateDefaultIsUnchanged()
	{
		var body = new IndexStep().Body(Context(aiIndex: false));

		body.Should().Be(
			@$"{{
                ""index_patterns"": [""docs*""],
                ""composed_of"": [ ""docs-template-mappings"", ""docs-template-settings"" ],
                ""priority"": 201,
                ""_meta"": {{
                    ""description"": ""Template installed by .NET ingest libraries (https://github.com/elastic/elastic-ingest-dotnet)"",
                    ""assembly_version"": ""{LibraryVersion.Current}"",
                    ""hash"": ""abc123""
                }}
            }}");
	}

	[Test]
	public void DataStreamTemplateAiIndexPutsTheAiIndexComponentsAroundTheGeneratedOnes()
	{
		var node = JsonNode.Parse(new DataStreamStep().Body(Context(aiIndex: true)))!;

		node["data_stream"].Should().NotBeNull();
		node["priority"]!.GetValue<int>().Should().Be(501);
		ComposedOf(node.ToJsonString()).Should().Equal(
			"ai-index@mappings", "docs-template-mappings", "docs-template-settings",
			"data-streams-mappings", "logs-settings", "logs-mappings", "ai-index@custom");
		node["ignore_missing_component_templates"]!.AsArray().Should().HaveCount(2);
	}

	[Test]
	public void DataStreamTemplateDefaultIsUnchanged()
	{
		var node = JsonNode.Parse(new DataStreamStep().Body(Context(aiIndex: false)))!;

		node["priority"]!.GetValue<int>().Should().Be(201);
		node["ignore_missing_component_templates"].Should().BeNull();
		ComposedOf(node.ToJsonString()).Should().Equal(
			"docs-template-mappings", "docs-template-settings",
			"data-streams-mappings", "logs-settings", "logs-mappings");
	}

	[Test]
	[Arguments(true)]
	[Arguments(false)]
	public async Task ChannelPassesTheTypeContextsAiIndexFlagToBootstrap(bool aiIndex)
	{
		var typeContext = new ElasticsearchTypeContext(
			() => "{}",
			() => "{}",
			() => "{}",
			"hash",
			"settings-hash",
			"mappings-hash",
			new IndexStrategy { WriteTarget = "ai-index-idx-docs" },
			new SearchStrategy(),
			EntityTarget.Index)
		{
			MappedType = typeof(TestDocument),
			AiIndex = aiIndex,
		};
		var real = IngestStrategy.Context<TestDocument>(typeContext);
		var recording = new RecordingStep();
		var strategy = new IngestStrategy<TestDocument>(
			real.TemplateName, real.TemplateWildcard, StepPlan.Create(BootstrapKeys.Available, [recording]), real.Target, real.AliasStrategy);
		var options = new IngestChannelOptions<TestDocument>(TestSetup.SharedTransport, strategy, typeContext);

		using var channel = new IngestChannel<TestDocument>(options);
		await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);

		recording.Inputs.Should().NotBeNull();
		recording.Inputs.AiIndex.Should().Be(aiIndex);
	}
}
