// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Collections.Generic;
using System.Linq;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>Writes the index template of a data stream, with the built-in component templates its type implies and, when given, a data retention.</summary>
public class DataStreamTemplateStep : IndexTemplateStep
{
	private readonly string? _dataRetention;

	/// <summary>Creates the step.</summary>
	public DataStreamTemplateStep()
	{ }

	/// <summary>Creates the step with a data retention for the data stream lifecycle.</summary>
	/// <param name="dataRetention">How long documents are kept, e.g. <c>30d</c>.</param>
	public DataStreamTemplateStep(string dataRetention) => _dataRetention = dataRetention ?? throw new System.ArgumentNullException(nameof(dataRetention));

	/// <inheritdoc />
	public override string Name => "DataStreamTemplate";

	/// <inheritdoc />
	protected override string BuildIndexTemplateBody(BootstrapInputs inputs, string channelHash)
	{
		var settingsName = $"{inputs.TemplateName}-settings";
		var mappingsName = $"{inputs.TemplateName}-mappings";

		var additionalComponents = GetInferredComponentTemplates(inputs);
		var additionalComponentsJson = string.Join(", ", additionalComponents.Select(a => $"\"{a}\""));

		var lifecycleBlock = GetLifecycleBlock();
		var mappingVersionFragment = TemplateMetadataHelper.BuildMappingVersionFragment(inputs.MappingVersion);
		var composedOf = AiIndexTemplate.ComposedOf(inputs, $"\"{mappingsName}\", \"{settingsName}\", {additionalComponentsJson}");
		var ignoreMissing = AiIndexTemplate.IgnoreMissingFragment(inputs);
		var priority = AiIndexTemplate.Priority(inputs);

		return @$"{{
                ""index_patterns"": [""{inputs.TemplateWildcard}""],
                ""data_stream"": {{ }},{lifecycleBlock}
                ""composed_of"": [ {composedOf} ],{ignoreMissing}
                ""priority"": {priority},
                ""_meta"": {{
                    ""description"": ""Template installed by .NET ingest libraries (https://github.com/elastic/elastic-ingest-dotnet)"",
                    ""assembly_version"": ""{LibraryVersion.Current}"",
                    ""hash"": ""{channelHash}""{mappingVersionFragment}
                }}
            }}";
	}

	private string GetLifecycleBlock()
	{
		if (string.IsNullOrEmpty(_dataRetention))
			return "";

		return $@"
                ""template"": {{ ""lifecycle"": {{ ""data_retention"": ""{_dataRetention}"" }} }},";
	}

	/// <summary>The component templates of the cluster a data stream of this type composes.</summary>
	protected static List<string> GetInferredComponentTemplates(BootstrapInputs inputs)
	{
		var components = new List<string>
		{
			"data-streams-mappings"
		};

		if (inputs.DataStreamType != null)
		{
			var type = inputs.DataStreamType.ToLowerInvariant();
			if (type == "logs")
				components.AddRange([
					"logs-settings",
					"logs-mappings"
				]);
			else if (type == "metrics")
				components.AddRange([
					"metrics-settings",
					"metrics-mappings"
				]);
		}

		return components;
	}
}
