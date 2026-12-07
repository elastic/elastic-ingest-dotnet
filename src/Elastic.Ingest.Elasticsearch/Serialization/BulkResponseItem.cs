// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Ingest.Elasticsearch.Serialization;

/// <summary> Represents a bulk response item</summary>
[JsonConverter(typeof(ItemConverter))]
public class BulkResponseItem
{
	/// <summary> The action that was used for the event (create/index) </summary>
	public string Action { get; internal set; } = null!;
	/// <summary> Elasticsearch error if any </summary>
	public ErrorCause? Error { get; internal set; }
	/// <summary> Status code from Elasticsearch writing the event </summary>
	public int Status { get; internal set; }

	/// <summary>
	/// The <c>_id</c> of the document, which is the only way to learn an id Elasticsearch generated.
	/// <c>null</c> when the response did not include it: it is only reported when requested with <see cref="Bulk.Track.Id"/>,
	/// see the <c>ReturnItemIdentity</c> option of the sender and the channels, and it is not known for requests that failed as a whole.
	/// </summary>
	public string? Id { get; internal set; }

	/// <summary>
	/// The concrete <c>_index</c> that received the document, for example the backing index behind an alias or data stream.
	/// <c>null</c> when the response did not include it, requested with <see cref="Bulk.Track.Index"/>, see <see cref="Id"/>.
	/// </summary>
	public string? Index { get; internal set; }

	/// <summary>
	/// What Elasticsearch reported about the failure store of the data stream for this item.
	/// <see cref="BulkFailureStoreStatus.NotReported"/> unless requested with <see cref="Bulk.Track.FailureStore"/>, and also when
	/// Elasticsearch had nothing to report. See <see cref="Id"/> for how the fields are requested.
	/// </summary>
	public BulkFailureStoreStatus FailureStore { get; internal set; }

	/// <summary>
	/// The ids of the ingest pipelines that ran for this item, in the order they ran. <c>null</c> when the response did not list them: they are only
	/// listed for an <c>index</c> or <c>create</c> that asked for it (<see cref="Bulk.BulkAction.ListExecutedPipelines"/>, or <see cref="Bulk.Track.ExecutedPipelines"/>
	/// for every item) and only reported when requested with <see cref="Bulk.Track.ExecutedPipelines"/>, see <see cref="Id"/>. Elasticsearch
	/// leaves the field out when no pipeline ran.
	/// </summary>
	public IReadOnlyList<string>? ExecutedPipelines { get; internal set; }

	/// <summary>
	/// What the write did: <c>created</c>, <c>updated</c>, <c>deleted</c>, <c>not_found</c> or <c>noop</c> (an <c>update</c> that changed nothing, see <see cref="Bulk.BulkAction.WithDetectNoop"/>).
	/// <c>null</c> unless requested with <see cref="Bulk.Track.Outcome"/>, see <see cref="Id"/>, and for items that failed.
	/// </summary>
	public string? Result { get; internal set; }

	/// <summary>The <c>_version</c> of the document after the write. <c>null</c> unless requested with <see cref="Bulk.Track.Outcome"/>.</summary>
	public long? Version { get; internal set; }

	/// <summary>The <c>_seq_no</c> of the write, for <see cref="Bulk.BulkAction.WithIfSeqNo"/>. <c>null</c> unless requested with <see cref="Bulk.Track.Outcome"/>.</summary>
	public long? SeqNo { get; internal set; }

	/// <summary>The <c>_primary_term</c> of the write, for <see cref="Bulk.BulkAction.WithIfSeqNo"/>. <c>null</c> unless requested with <see cref="Bulk.Track.Outcome"/>.</summary>
	public long? PrimaryTerm { get; internal set; }
}

internal sealed class ItemConverter : JsonConverter<BulkResponseItem>
{
	private static readonly string[] ActionNames =
	[
		"index",
		"create",
		"update",
		"delete"
	];

	// Successful items carry no per item state, so they are shared instead of allocated per response item.
	private static readonly BulkResponseItem[] SuccessItems = CreateSuccessItems();

	private static BulkResponseItem[] CreateSuccessItems()
	{
		var items = new BulkResponseItem[4 * 2];
		for (var a = 0; a < 4; a++)
		{
			items[a * 2] = new BulkResponseItem
			{
				Status = 200,
				Action = ActionNames[a]
			};
			items[a * 2 + 1] = new BulkResponseItem
			{
				Status = 201,
				Action = ActionNames[a]
			};
		}
		return items;
	}

	private static BulkResponseItem? GetSuccessItem(string action, int status)
	{
		if (status != 200 && status != 201)
			return null;
		var a = action switch
		{
			"index" => 0,
			"create" => 1,
			"update" => 2,
			"delete" => 3,
			_ => -1
		};
		return a < 0 ? null : SuccessItems[a * 2 + (status == 200 ? 0 : 1)];
	}

	public override BulkResponseItem Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
	{
		string? lastIndex = null;
		return ReadItem(ref reader, ref lastIndex)!;
	}

	/// <summary>
	/// Reads one <c>{"index":{...}}</c> item and leaves the reader on its closing brace.
	/// <paramref name="lastIndex"/> lets a caller reading many items reuse the index string: items of one request mostly share it.
	/// </summary>
	internal static BulkResponseItem? ReadItem(ref Utf8JsonReader reader, ref string? lastIndex)
	{
		//TODO nasty null return
		if (reader.TokenType != JsonTokenType.StartObject)
			return null;

		reader.Read();
		var depth = reader.CurrentDepth;
		var status = 0;
		ErrorCause? error = null;
		string? id = null, index = null;
		var failureStore = BulkFailureStoreStatus.NotReported;
		List<string>? executedPipelines = null;
		string? result = null;
		long? version = null, seqNo = null, primaryTerm = null;
		var action = ReadActionName(ref reader);
		while (reader.Read() && reader.CurrentDepth >= depth)
		{
			// Values we do not use, or that have an unexpected type, are stepped over whole below, so only property names
			// of the action object itself are ever visited and a nested object such as _shards can never be mistaken for it.
			if (reader.TokenType != JsonTokenType.PropertyName)
				continue;

			if (reader.ValueTextEquals("status"u8))
			{
				reader.Read();
				status = reader.GetInt32();
			}
			else if (reader.ValueTextEquals("error"u8))
			{
				reader.Read();
				error = JsonSerializer.Deserialize<ErrorCause>(ref reader, ElasticsearchTransportSerializerContext.Default.ErrorCause);
			}
			else if (reader.ValueTextEquals("_id"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.String)
					id = reader.GetString();
				else
					reader.Skip();
			}
			else if (reader.ValueTextEquals("_index"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.String)
				{
					if (lastIndex is not null && reader.ValueTextEquals(lastIndex))
						index = lastIndex;
					else
						index = lastIndex = reader.GetString();
				}
				else
					reader.Skip();
			}
			else if (reader.ValueTextEquals("failure_store"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.String)
					failureStore = ReadFailureStore(ref reader);
				else
					reader.Skip();
			}
			else if (reader.ValueTextEquals("executed_pipelines"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.StartArray)
				{
					executedPipelines = [];
					while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
					{
						if (reader.TokenType == JsonTokenType.String)
							executedPipelines.Add(reader.GetString()!);
						else
							reader.Skip();
					}
				}
				else
					reader.Skip();
			}
			else if (reader.ValueTextEquals("result"u8))
			{
				reader.Read();
				if (reader.TokenType == JsonTokenType.String)
					result = ReadResult(ref reader);
				else
					reader.Skip();
			}
			else if (reader.ValueTextEquals("_version"u8))
				version = ReadLong(ref reader);
			else if (reader.ValueTextEquals("_seq_no"u8))
				seqNo = ReadLong(ref reader);
			else if (reader.ValueTextEquals("_primary_term"u8))
				primaryTerm = ReadLong(ref reader);
			else
			{
				// not interesting: step over the value, including nested objects and arrays
				reader.Read();
				reader.Skip();
			}
		}

		// The result and the version are in every response: they are kept only for a request that asked for the outcome, which is when
		// the sequence number is there too, so that items of every other request stay shared.
		if (seqNo is null)
		{
			result = null;
			version = null;
			primaryTerm = null;
		}

		// Items without per item state (no error, no id, no index, no failure store status) are shared instead of allocated.
		if (
			error is null && id is null && index is null && executedPipelines is null && seqNo is null && failureStore == BulkFailureStoreStatus.NotReported &&
			GetSuccessItem(action, status) is { } shared
		)
			return shared;

		return new BulkResponseItem
		{
			Action = action,
			Status = status,
			Error = error,
			Id = id,
			Index = index,
			FailureStore = failureStore,
			ExecutedPipelines = executedPipelines,
			Result = result,
			Version = version,
			SeqNo = seqNo,
			PrimaryTerm = primaryTerm
		};
	}

	// a number of another type is stepped over: null
	private static long? ReadLong(ref Utf8JsonReader reader)
	{
		reader.Read();
		if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var value))
			return value;
		reader.Skip();
		return null;
	}

	private static string ReadResult(ref Utf8JsonReader reader)
	{
		if (reader.ValueTextEquals("created"u8))
			return "created";
		if (reader.ValueTextEquals("updated"u8))
			return "updated";
		if (reader.ValueTextEquals("deleted"u8))
			return "deleted";
		if (reader.ValueTextEquals("not_found"u8))
			return "not_found";
		if (reader.ValueTextEquals("noop"u8))
			return "noop";
		return reader.GetString()!;
	}

	private static BulkFailureStoreStatus ReadFailureStore(ref Utf8JsonReader reader)
	{
		if (reader.ValueTextEquals("used"u8))
			return BulkFailureStoreStatus.Used;
		if (reader.ValueTextEquals("failed"u8))
			return BulkFailureStoreStatus.Failed;
		if (reader.ValueTextEquals("not_enabled"u8))
			return BulkFailureStoreStatus.NotEnabled;
		return BulkFailureStoreStatus.Unknown;
	}

	private static string ReadActionName(ref Utf8JsonReader reader)
	{
		if (reader.ValueTextEquals("index"u8))
			return ActionNames[0];
		if (reader.ValueTextEquals("create"u8))
			return ActionNames[1];
		if (reader.ValueTextEquals("update"u8))
			return ActionNames[2];
		if (reader.ValueTextEquals("delete"u8))
			return ActionNames[3];
		return reader.GetString()!;
	}

	public override void Write(Utf8JsonWriter writer, BulkResponseItem value, JsonSerializerOptions options)
	{
		// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
		if (value is null)
		{
			writer.WriteNullValue();
			return;
		}

		writer.WriteStartObject();
		writer.WritePropertyName(value.Action);
		writer.WriteStartObject();

		if (value.Error != null)
		{
			writer.WritePropertyName("error");
			JsonSerializer.Serialize(writer, value.Error, ElasticsearchTransportSerializerContext.Default.ErrorCause);
		}

		if (value.Index != null)
			writer.WriteString("_index", value.Index);
		if (value.Id != null)
			writer.WriteString("_id", value.Id);
		if (value.ExecutedPipelines is { } pipelines)
		{
			writer.WriteStartArray("executed_pipelines");
			foreach (var pipeline in pipelines)
				writer.WriteStringValue(pipeline);
			writer.WriteEndArray();
		}
		if (value.Result != null)
			writer.WriteString("result", value.Result);
		if (value.Version is { } version)
			writer.WriteNumber("_version", version);
		if (value.SeqNo is { } seqNo)
			writer.WriteNumber("_seq_no", seqNo);
		if (value.PrimaryTerm is { } primaryTerm)
			writer.WriteNumber("_primary_term", primaryTerm);
		writer.WriteNumber("status", value.Status);
		writer.WriteEndObject();
		writer.WriteEndObject();
	}
}
