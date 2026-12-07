// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Ingest.Elasticsearch.Serialization;

/// <summary> Represents the _bulk operation meta-header </summary>
public abstract class BulkOperationHeader
{
	/// <summary> The index or data stream to write to </summary>
	[JsonPropertyName("_index")]
	public string? Index { get; init; }

	/// <summary> The id of the object being written </summary>
	[JsonPropertyName("_id")]
	public string? Id { get; init; }

	/// <summary> Require <see cref="Index"/> to point to an alias </summary>
	[JsonPropertyName("require_alias")]
	public bool? RequireAlias { get; init; }

	/// <summary>
	/// Ask Elasticsearch to list the ingest pipelines that ran for the document, reported as <see cref="BulkResponseItem.ExecutedPipelines"/> when the
	/// response is asked to carry them. Written for index and create operations only.
	/// </summary>
	[JsonPropertyName("list_executed_pipelines")]
	public bool? ListExecutedPipelines { get; init; }

	/// <summary> The routing value that picks the shard </summary>
	[JsonPropertyName("routing")]
	public string? Routing { get; init; }

	/// <summary> Only write when the stored document has this sequence number, set together with <see cref="IfPrimaryTerm"/> </summary>
	[JsonPropertyName("if_seq_no")]
	public long? IfSeqNo { get; init; }

	/// <summary> Only write when the stored document has this primary term, set together with <see cref="IfSeqNo"/> </summary>
	[JsonPropertyName("if_primary_term")]
	public long? IfPrimaryTerm { get; init; }

	internal virtual BulkActionOptions? ToOptions() =>
		Routing is null && IfSeqNo is null && IfPrimaryTerm is null
			? null
			: new BulkActionOptions
			{
				Routing = Routing,
				IfSeqNo = IfSeqNo,
				IfPrimaryTerm = IfPrimaryTerm
			};
}

/// <summary> Represents the _bulk create operation meta-header </summary>
[JsonConverter(typeof(BulkOperationHeaderConverter<CreateOperation>))]
public class CreateOperation : BulkOperationHeader
{
	/// <summary>  </summary>
	[JsonPropertyName("dynamic_templates")]
	public Dictionary<string, string>? DynamicTemplates { get; init; }

	/// <summary> The parameters for the dynamic templates, per field </summary>
	[JsonPropertyName("dynamic_template_params")]
	public Dictionary<string, Dictionary<string, string>>? DynamicTemplateParams { get; init; }

	/// <summary> The ingest pipeline for the document, instead of the one of the request </summary>
	[JsonPropertyName("pipeline")]
	public string? Pipeline { get; init; }

	/// <summary> The version to compare with the stored document </summary>
	[JsonPropertyName("version")]
	public long? Version { get; init; }

	/// <summary> How <see cref="Version"/> is compared, internal when not set </summary>
	[JsonPropertyName("version_type")]
	public BulkVersionType? VersionType { get; init; }

	/// <summary> Fail when the target is not a data stream </summary>
	[JsonPropertyName("require_data_stream")]
	public bool? RequireDataStream { get; init; }

	internal override BulkActionOptions? ToOptions() =>
		BulkOperationHeaderConverterHelpers.WriteOptions(base.ToOptions(), Pipeline, Version, VersionType, RequireDataStream, DynamicTemplateParams);
}

/// <summary> Represents the _bulk index operation meta-header </summary>
[JsonConverter(typeof(BulkOperationHeaderConverter<IndexOperation>))]
public class IndexOperation : BulkOperationHeader
{
	/// <summary>  </summary>
	[JsonPropertyName("dynamic_templates")]
	public Dictionary<string, string>? DynamicTemplates { get; init; }

	/// <summary> The parameters for the dynamic templates, per field </summary>
	[JsonPropertyName("dynamic_template_params")]
	public Dictionary<string, Dictionary<string, string>>? DynamicTemplateParams { get; init; }

	/// <summary> The ingest pipeline for the document, instead of the one of the request </summary>
	[JsonPropertyName("pipeline")]
	public string? Pipeline { get; init; }

	/// <summary> The version to compare with the stored document </summary>
	[JsonPropertyName("version")]
	public long? Version { get; init; }

	/// <summary> How <see cref="Version"/> is compared, internal when not set </summary>
	[JsonPropertyName("version_type")]
	public BulkVersionType? VersionType { get; init; }

	/// <summary> Fail when the target is not a data stream </summary>
	[JsonPropertyName("require_data_stream")]
	public bool? RequireDataStream { get; init; }

	internal override BulkActionOptions? ToOptions() =>
		BulkOperationHeaderConverterHelpers.WriteOptions(base.ToOptions(), Pipeline, Version, VersionType, RequireDataStream, DynamicTemplateParams);
}

/// <summary> Represents the _bulk delete operation meta-header </summary>
[JsonConverter(typeof(BulkOperationHeaderConverter<DeleteOperation>))]
public class DeleteOperation : BulkOperationHeader
{
	/// <summary> The version to compare with the stored document </summary>
	[JsonPropertyName("version")]
	public long? Version { get; init; }

	/// <summary> How <see cref="Version"/> is compared, internal when not set </summary>
	[JsonPropertyName("version_type")]
	public BulkVersionType? VersionType { get; init; }

	internal override BulkActionOptions? ToOptions()
	{
		var options = base.ToOptions();
		if (Version is null && VersionType is null)
			return options;
		options = options?.Clone() ?? new BulkActionOptions();
		options.Version = Version;
		options.VersionType = VersionType ?? BulkVersionType.Internal;
		return options;
	}
}

/// <summary> Represents the _bulk update operation meta-header </summary>
[JsonConverter(typeof(BulkOperationHeaderConverter<UpdateOperation>))]
public class UpdateOperation : BulkOperationHeader
{
	/// <summary> How many times Elasticsearch retries the update when it hits a version conflict </summary>
	[JsonPropertyName("retry_on_conflict")]
	public int? RetryOnConflict { get; init; }

	/// <summary> The ingest pipeline for the upsert document, instead of the one of the request </summary>
	[JsonPropertyName("pipeline")]
	public string? Pipeline { get; init; }

	internal override BulkActionOptions? ToOptions()
	{
		var options = base.ToOptions();
		if (RetryOnConflict is null && Pipeline is null)
			return options;
		options = options?.Clone() ?? new BulkActionOptions();
		options.RetryOnConflict = RetryOnConflict;
		options.Pipeline = Pipeline;
		return options;
	}
}

/// <summary> Represents the _bulk update operation meta-header </summary>
[JsonConverter(typeof(BulkOperationHeaderConverter<ScriptedHashUpdateOperation>))]
public class ScriptedHashUpdateOperation : BulkOperationHeader
{
	/// <summary>  </summary>
	public required HashedBulkUpdate UpdateInformation { get; init; }

	/// <summary> How many times Elasticsearch retries the update when it hits a version conflict </summary>
	[JsonPropertyName("retry_on_conflict")]
	public int? RetryOnConflict { get; init; }

	internal override BulkActionOptions? ToOptions()
	{
		var options = base.ToOptions();
		if (RetryOnConflict is null)
			return options;
		options = options?.Clone() ?? new BulkActionOptions();
		options.RetryOnConflict = RetryOnConflict;
		return options;
	}
}

internal sealed class BulkOperationHeaderConverter<THeader> : JsonConverter<THeader> where THeader : BulkOperationHeader
{
	public override THeader Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotImplementedException();

	// the one writer of an action line is the one the senders and channels use, so a header and the action it converts to cannot differ
	public override void Write(Utf8JsonWriter writer, THeader value, JsonSerializerOptions options)
	{
		var action = BulkAction.From(value);
		BulkNdjsonWriter.WriteActionLine(writer, in action);
	}
}

internal static class BulkOperationHeaderConverterHelpers
{
	public static BulkActionOptions? WriteOptions(
		BulkActionOptions? baseOptions,
		string? pipeline,
		long? version,
		BulkVersionType? versionType,
		bool? requireDataStream,
		Dictionary<string, Dictionary<string, string>>? templateParams
	)
	{
		if (pipeline is null && version is null && versionType is null && requireDataStream is not true && templateParams is null)
			return baseOptions;
		var options = baseOptions?.Clone() ?? new BulkActionOptions();
		options.Pipeline = pipeline;
		options.Version = version;
		options.VersionType = versionType ?? BulkVersionType.Internal;
		options.RequireDataStream = requireDataStream == true;
		if (templateParams is not null)
		{
			var copy = new Dictionary<string, IReadOnlyDictionary<string, string>>(templateParams.Count);
			foreach (var kv in templateParams)
				copy[kv.Key] = kv.Value;
			options.DynamicTemplateParams = copy;
		}
		return options;
	}
}
