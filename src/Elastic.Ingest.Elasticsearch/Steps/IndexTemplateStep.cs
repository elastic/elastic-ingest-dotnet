// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Transport;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// Writes the index template that composes the component templates, unless the one on the cluster has the hash of this channel (or a newer
/// <c>mapping_version</c>).
/// </summary>
public class IndexTemplateStep : BootstrapStep
{
	/// <inheritdoc />
	public override string Name => "IndexTemplate";

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Requires { get; } =
	[
		BootstrapKeys.Inputs,
		BootstrapKeys.ChannelHash
	];

	/// <inheritdoc />
	public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		var inputs = context.Get(BootstrapKeys.Inputs);
		var channelHash = context.Get(BootstrapKeys.ChannelHash);

		if (await IndexTemplateExistsAsync(context, inputs.TemplateName, ctx).ConfigureAwait(false))
		{
			var meta = await TemplateMetadataHelper.FetchMetaAsync(context.Transport, inputs.TemplateName, ctx).ConfigureAwait(false);
			if (TemplateMetadataHelper.ShouldSkipBootstrap(meta, channelHash, inputs.MappingVersion))
				return StepOutcome.Skipped("the index template is up to date");
		}

		var body = BuildIndexTemplateBody(inputs, channelHash);
		var response = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.PUT, $"_index_template/{inputs.TemplateName}", PostData.String(body), cancellationToken: ctx)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode
			? StepOutcome.Succeeded()
			: Fail(
				Describe($"Failure to create index template for {inputs.TemplateWildcard}: {response}", response.ApiCallDetails),
				response.ApiCallDetails.OriginalException
			);
	}

	/// <summary>The body of the index template.</summary>
	/// <param name="inputs">What the step is told about the channel.</param>
	/// <param name="channelHash">The hash of the component templates.</param>
	protected virtual string BuildIndexTemplateBody(BootstrapInputs inputs, string channelHash)
	{
		var settingsName = $"{inputs.TemplateName}-settings";
		var mappingsName = $"{inputs.TemplateName}-mappings";
		var mappingVersionFragment = TemplateMetadataHelper.BuildMappingVersionFragment(inputs.MappingVersion);
		var composedOf = AiIndexTemplate.ComposedOf(inputs, $"\"{mappingsName}\", \"{settingsName}\"");
		var ignoreMissing = AiIndexTemplate.IgnoreMissingFragment(inputs);
		var priority = AiIndexTemplate.Priority(inputs);

		return @$"{{
                ""index_patterns"": [""{inputs.TemplateWildcard}""],
                ""composed_of"": [ {composedOf} ],{ignoreMissing}
                ""priority"": {priority},
                ""_meta"": {{
                    ""description"": ""Template installed by .NET ingest libraries (https://github.com/elastic/elastic-ingest-dotnet)"",
                    ""assembly_version"": ""{LibraryVersion.Current}"",
                    ""hash"": ""{channelHash}""{mappingVersionFragment}
                }}
            }}";
	}

	private static async Task<bool> IndexTemplateExistsAsync(IngestContext context, string name, CancellationToken ctx)
	{
		var response = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.HEAD, $"_index_template/{name}", cancellationToken: ctx)
			.ConfigureAwait(false);
		return response.ApiCallDetails.HttpStatusCode is 200;
	}
}
