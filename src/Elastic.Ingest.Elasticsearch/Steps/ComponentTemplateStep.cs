// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Transport;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// Writes the settings and the mappings component templates, and provides the hash of the two as <see cref="BootstrapKeys.ChannelHash"/>.
/// The templates of a newer deployment (a higher <c>mapping_version</c>) are left alone, before any of them is written.
/// </summary>
public class ComponentTemplateStep : BootstrapStep
{
	private readonly string? _ilmPolicy;

	/// <summary>Creates the step.</summary>
	public ComponentTemplateStep()
	{ }

	/// <summary>Creates the step with an ILM policy for the index settings. A serverless cluster has no ILM, so there it is left out.</summary>
	/// <param name="ilmPolicy">The name of the ILM policy.</param>
	public ComponentTemplateStep(string ilmPolicy) => _ilmPolicy = ilmPolicy ?? throw new ArgumentNullException(nameof(ilmPolicy));

	/// <inheritdoc />
	public override string Name => "ComponentTemplate";

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Requires { get; } =
	[
		BootstrapKeys.Inputs,
		BootstrapKeys.IsServerless
	];

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Provides { get; } =
	[
		BootstrapKeys.ChannelHash
	];

	/// <inheritdoc />
	public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		var inputs = context.Get(BootstrapKeys.Inputs);
		var (settingsName, settingsBody) = GetSettingsComponentTemplate(inputs, context.Get(BootstrapKeys.IsServerless));
		var (mappingsName, mappingsBody) = GetMappingsComponentTemplate(inputs);
		var hash = HashedBulkUpdate.CreateHash(settingsName, settingsBody, mappingsName, mappingsBody);

		// a newer deployment's templates are left alone, before any of them is written
		var remote = await TemplateMetadataHelper.FetchMetaAsync(context.Transport, inputs.TemplateName, ctx).ConfigureAwait(false);
		if (TemplateMetadataHelper.RemoteIsNewer(remote, inputs.MappingVersion))
		{
			context.Set(BootstrapKeys.ChannelHash, hash);
			return StepOutcome.Succeeded();
		}

		var failure = await PutComponentTemplateAsync(context, inputs, settingsName, settingsBody, ctx).ConfigureAwait(
			false
		) ?? await PutComponentTemplateAsync(context, inputs, mappingsName, mappingsBody, ctx).ConfigureAwait(false);
		if (failure is { } f)
			return f;

		context.Set(BootstrapKeys.ChannelHash, hash);
		return StepOutcome.Succeeded();
	}

	private (string name, string body) GetSettingsComponentTemplate(BootstrapInputs inputs, bool isServerless)
	{
		var overallSettings = new Dictionary<string, string>();
		if (!isServerless && _ilmPolicy is not null)
			overallSettings["index.lifecycle.name"] = _ilmPolicy;

		if (inputs.IndexSettings != null)
			foreach (var kv in inputs.IndexSettings)
				overallSettings[kv.Key] = kv.Value;

		var settings = new StringBuilder("{");
		var settingsAsJson = string.Join(",\n", overallSettings.Select(kv => $"  \"{kv.Key}\": \"{kv.Value}\""));
		if (!string.IsNullOrWhiteSpace(settingsAsJson))
			settings.Append('\n').Append(settingsAsJson).Append('\n');
		settings.Append('}');

		var settingsName = $"{inputs.TemplateName}-settings";
		var mappingVersionFragment = TemplateMetadataHelper.BuildMappingVersionFragment(inputs.MappingVersion);
		var settingsBody =
			$@"{{
              ""template"": {{
                ""settings"": {settings}
              }},
              ""_meta"": {{
                ""description"": ""Template installed by .NET ingest libraries (https://github.com/elastic/elastic-ingest-dotnet)"",
                ""assembly_version"": ""{LibraryVersion.Current}""{mappingVersionFragment}
              }}
            }}";
		return (settingsName, settingsBody);
	}

	private static (string name, string body) GetMappingsComponentTemplate(BootstrapInputs inputs)
	{
		var mappingsName = $"{inputs.TemplateName}-mappings";
		var mappings = inputs.GetMappingsJson?.Invoke() ?? "{}";
		var settings = inputs.GetMappingSettings?.Invoke() ?? "{}";
		var mappingVersionFragment = TemplateMetadataHelper.BuildMappingVersionFragment(inputs.MappingVersion);
		var mappingsBody =
			$@"{{
              ""template"": {{
                ""settings"": {settings},
                ""mappings"": {mappings}
              }},
              ""_meta"": {{
                ""description"": ""Template installed by .NET ingest libraries (https://github.com/elastic/elastic-ingest-dotnet)"",
                ""assembly_version"": ""{LibraryVersion.Current}""{mappingVersionFragment}
              }}
            }}";
		return (mappingsName, mappingsBody);
	}

	private static async Task<StepOutcome?> PutComponentTemplateAsync(
		IngestContext context,
		BootstrapInputs inputs,
		string name,
		string body,
		CancellationToken ctx
	)
	{
		var response = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.PUT, $"_component_template/{name}", PostData.String(body), cancellationToken: ctx)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode
			? null
			: Fail(
				Describe($"Failure to create component template `{name}` for {inputs.TemplateWildcard}: {response}", response.ApiCallDetails),
				response.ApiCallDetails.OriginalException
			);
	}
}
