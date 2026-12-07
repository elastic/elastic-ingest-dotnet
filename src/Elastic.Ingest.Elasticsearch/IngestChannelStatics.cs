// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;

namespace Elastic.Ingest.Elasticsearch;

internal static class IngestChannelStatics
{
	/// <summary>Every flag of <see cref="Track"/> that exists: the options refuse a value with another bit set.</summary>
	public const Track AllTrack = Track.Id | Track.Index | Track.FailureStore | Track.ExecutedPipelines | Track.Outcome;

	public static readonly byte[] LineFeed =
	[
		(byte)'\n'
	];

	public static readonly byte[] DocUpdateHeaderStart = "{\"doc_as_upsert\": true, \"doc\": "u8.ToArray();
	public static readonly byte[] DocUpdateHeaderEnd = " }"u8.ToArray();

	public static readonly byte[] ScriptedHashUpsertStart = "{ \"scripted_upsert\": true, \"upsert\": {}, \"script\": { \"source\": \"if (ctx._source."u8.ToArray();

	public static readonly byte[] ScriptedHashUpsertAfterIfCheck = " == params.hash ) { "u8.ToArray();

	public static readonly byte[] ScriptedHashUpdateScript = "ctx.op = 'noop'"u8.ToArray();

	public static readonly byte[] ScriptedHashParamComma = ", "u8.ToArray();
	public static readonly byte[] ScriptedHashKeySeparator = ": "u8.ToArray();

	public static readonly byte[] ScriptedHashElseBranchStart = " } else { ctx._source = params.doc; ctx._source."u8.ToArray();

	public static readonly byte[] ScriptedHashElseBranchEnd = " = params.hash } \", \"params\": { \"hash\": "u8.ToArray();

	public static readonly byte[] ScriptHashDocAsParameter = ", \"doc\":"u8.ToArray();

	public static readonly byte[] ScriptedHashUpsertEnd = " } } }"u8.ToArray();

	public const string DefaultBulkPathAndQuery = "_bulk?filter_path=errors,error,items.*.status,items.*.error,items.*.result,items.*._version";

	private const string DefaultBulkFilterPath = "filter_path=errors,error,items.*.status,items.*.error,items.*.result,items.*._version";

	/// <summary>
	/// Adds <c>items.*._id</c> and/or <c>items.*._index</c> to the <c>filter_path</c> of a bulk url built from
	/// <see cref="DefaultBulkPathAndQuery"/>, so the response reports them. Fields that are already requested are not added twice.
	/// </summary>
	public static string WithItemIdentity(string bulkPathAndQuery, Track track)
	{
		var extra = string.Empty;
		if ((track & Track.Id) != 0 && !bulkPathAndQuery.Contains("items.*._id", System.StringComparison.Ordinal))
			extra += ",items.*._id";
		if ((track & Track.Index) != 0 && !bulkPathAndQuery.Contains("items.*._index", System.StringComparison.Ordinal))
			extra += ",items.*._index";
		if ((track & Track.FailureStore) != 0 && !bulkPathAndQuery.Contains("items.*.failure_store", System.StringComparison.Ordinal))
			extra += ",items.*.failure_store";
		if ((track & Track.ExecutedPipelines) != 0 && !bulkPathAndQuery.Contains("items.*.executed_pipelines", System.StringComparison.Ordinal))
			extra += ",items.*.executed_pipelines";
		if ((track & Track.Outcome) != 0)
		{
			// the result and the version are in the default filter_path already
			if (!bulkPathAndQuery.Contains("items.*._seq_no", System.StringComparison.Ordinal))
				extra += ",items.*._seq_no";
			if (!bulkPathAndQuery.Contains("items.*._primary_term", System.StringComparison.Ordinal))
				extra += ",items.*._primary_term";
		}
		return extra.Length == 0 ? bulkPathAndQuery : bulkPathAndQuery.Replace(DefaultBulkFilterPath, DefaultBulkFilterPath + extra);
	}

	/// <summary>
	/// Appends the <c>pipeline</c>, <c>require_data_stream</c>, <c>include_source_on_error</c> and <c>list_executed_pipelines</c> parameters, in that order, to a bulk url.
	/// A parameter that is not set is not sent, so with none set the url is returned as it is. The pipeline id is escaped.
	/// </summary>
	public static string WithBulkParameters(
		string bulkPathAndQuery,
		string? pipeline,
		bool requireDataStream,
		bool? includeSourceOnError,
		bool listExecutedPipelines = false,
		System.TimeSpan? serverTimeout = null,
		string? waitForActiveShards = null,
		string? routing = null,
		bool requireAlias = false
	)
	{
		if (
			pipeline is null && !requireDataStream && includeSourceOnError is null && !listExecutedPipelines && serverTimeout is null &&
			waitForActiveShards is null && routing is null && !requireAlias
		)
			return bulkPathAndQuery;

		var url = new System.Text.StringBuilder(bulkPathAndQuery, bulkPathAndQuery.Length + 64);
		var separator = HasQuery(bulkPathAndQuery) ? '&' : '?';
		if (pipeline is not null)
		{
			url.Append(separator).Append("pipeline=").Append(System.Uri.EscapeDataString(pipeline));
			separator = '&';
		}
		if (requireDataStream)
		{
			url.Append(separator).Append("require_data_stream=true");
			separator = '&';
		}
		if (includeSourceOnError is { } include)
		{
			url.Append(separator).Append("include_source_on_error=").Append(include ? "true" : "false");
			separator = '&';
		}
		if (listExecutedPipelines)
		{
			url.Append(separator).Append("list_executed_pipelines=true");
			separator = '&';
		}
		if (serverTimeout is { } timeout)
		{
			url
				.Append(separator)
				.Append("timeout=")
				.Append(ValidateServerTimeout(timeout, nameof(serverTimeout)).ToString(System.Globalization.CultureInfo.InvariantCulture))
				.Append("ms");
			separator = '&';
		}
		if (waitForActiveShards is not null)
		{
			url.Append(separator).Append("wait_for_active_shards=").Append(System.Uri.EscapeDataString(waitForActiveShards));
			separator = '&';
		}
		if (routing is not null)
		{
			url.Append(separator).Append("routing=").Append(System.Uri.EscapeDataString(routing));
			separator = '&';
		}
		if (requireAlias)
			url.Append(separator).Append("require_alias=true");
		return url.ToString();
	}

	// a loop: string.Contains(char) does not exist on netstandard2.0, and the analyzers ask for it on the newer targets
	private static bool HasQuery(string url)
	{
		foreach (var c in url)
			if (c == '?')
				return true;
		return false;
	}

	/// <summary>Throws when a pipeline id is set but empty or whitespace, which would send <c>pipeline=</c> and fail every request.</summary>
	/// <summary>The server side timeout in whole milliseconds. Elasticsearch takes <c>timeout</c> as a time value, and <c>0</c> or less is not one.</summary>
	public static long ValidateServerTimeout(System.TimeSpan? timeout, string paramName)
	{
		if (timeout is not { } value || value <= System.TimeSpan.Zero || value.TotalMilliseconds < 1)
			throw new System.ArgumentOutOfRangeException(paramName, timeout, "A timeout must be at least a millisecond.");
		return (long)value.TotalMilliseconds;
	}

	/// <summary><c>all</c>, or a number of shard copies.</summary>
	public static string? ValidateWaitForActiveShards(string? value, string paramName)
	{
		if (
			value is null || value == "all" ||
			(int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 0)
		)
			return value;
		throw new System.ArgumentException("wait_for_active_shards is \"all\" or a number of shard copies, for example \"2\".", paramName);
	}

	public static string? ValidateRouting(string? routing, string paramName)
	{
		if (routing is not null && routing.Length == 0)
			throw new System.ArgumentException("A routing value must not be empty. Use null to send none.", paramName);
		return routing;
	}

	public static string? ValidatePipeline(string? pipeline, string paramName)
	{
		if (pipeline is not null && string.IsNullOrWhiteSpace(pipeline))
			throw new System.ArgumentException("A pipeline id must not be empty or whitespace. Use null to send no pipeline.", paramName);
		return pipeline;
	}

	public static readonly HashSet<int> RetryStatusCodes =
	[
		502,
		503,
		504,
		429
	];

	/// <summary>
	/// Whether a whole <c>_bulk</c> request that was answered with this status is sent again: a 429 (rejected for load) and a 503 (the
	/// node or the cluster could not take it). Both say the request was not processed, so sending it again indexes nothing twice. A 502 or a 504
	/// does not say that, a gateway may have forwarded the request, so it is reported, not sent again. The same statuses on a single item are
	/// in <see cref="RetryStatusCodes"/>: an item that failed says which of the documents did not make it.
	/// </summary>
	internal static bool RetriesWholeRequest(int? status) => status is 429 or 503;

	public static readonly JsonSerializerOptions SerializerOptions = new(IngestSerializationContext.Default.Options)
	{
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public static readonly JsonWriterOptions WriterOptions =
	// SkipValidation as we write ndjson
	new()
	{
		Encoder = SerializerOptions.Encoder,
		Indented = SerializerOptions.WriteIndented,
		SkipValidation = true
	};
}
