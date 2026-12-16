// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Transport;
using static Elastic.Ingest.Elasticsearch.IngestChannelStatics;

namespace Elastic.Ingest.Elasticsearch;

// The records of an Elasticsearch channel: what is written to a spool (docs/architecture/disk-spool.md). A record is the NDJSON of one bulk
// operation, the action line and the source line, as it goes on the wire, so a batch that is replayed from disk is the request body as it is.
public abstract partial class IngestChannelBase<TDocument, TChannelOptions>
{
	[ThreadStatic]
	private static Utf8JsonWriter? _recordWriter;

	/// <summary>
	/// Whether this channel can write records, which a <see cref="Elastic.Channels.BufferOptions.Spool"/> needs. A custom
	/// <c>EventWriter</c> frames events its own way, so a spool and a custom writer do not go together.
	/// </summary>
	protected override bool SupportsRecords =>
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
		Options.EventWriter?.WriteToArrayBuffer is null &&
#endif
		Options.EventWriter?.WriteToStreamAsync is null;

	/// <inheritdoc />
	[UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026:RequiresUnreferencedCode", Justification = "We always provide a static JsonTypeInfoResolver")]
	[UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode", Justification = "We always provide a static JsonTypeInfoResolver")]
	protected override void WriteRecord(TDocument item, IBufferWriter<byte> writer)
	{
		var action = CreateBulkOperationHeader(item);
		var json = _recordWriter;
		_recordWriter = null;
		if (json is null)
			json = new Utf8JsonWriter(writer, WriterOptions);
		else
			json.Reset(writer);
		try
		{
			// an operation without a document, a delete, is the action line alone
			if (!BulkNdjsonWriter.WritePrefix(writer, json, in action))
				return;
			JsonSerializer.Serialize(json, item, Options.SerializerOptions);
			json.Flush();
			json.Reset();
			BulkNdjsonWriter.WriteSuffix(writer, in action);
		}
		finally
		{
			json.Reset();
			_recordWriter = json;
		}
	}

	/// <inheritdoc />
	protected override string? RecordTarget => EffectiveBulkPathAndQuery;

	/// <inheritdoc />
	protected override async Task<BulkResponse> ExportRecordsAsync(RecordBatch batch, CancellationToken ctx = default)
	{
		ctx = ctx == default ? TokenSource.Token : ctx;
		if (Options.BootstrapMethod != BootstrapMethod.None)
			await EnsureBootstrappedAsync(ctx).ConfigureAwait(false);

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
		if (Options.BufferOptions.OutboundBufferMaxBytes is { } maxBytes && batch.Count > 1 && batch.Body.Length > maxBytes)
			return await ExportRecordsInPartsAsync(batch, maxBytes, ctx).ConfigureAwait(false);
#endif
		return await SendRecordsAsync(batch, ctx).ConfigureAwait(false);
	}

	// The body is the memory of the batch, slice by slice: nothing is joined or copied to send it.
	private Task<BulkResponse> SendRecordsAsync(RecordBatch batch, CancellationToken ctx) =>
		Options.Transport.RequestAsync<BulkResponse>(
			HttpMethod.POST,
			batch.Target ?? EffectiveBulkPathAndQuery,
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
			PostData.ReadOnlySequence(batch.Body),
#else
			PostData.StreamHandler(batch, (b, stream) =>
			{
				foreach (var segment in b.Body)
				{
					var bytes = segment.ToArray();
					stream.Write(bytes, 0, bytes.Length);
				}
			}, async (b, stream, token) =>
			{
				foreach (var segment in b.Body)
				{
					var bytes = segment.ToArray();
					await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
				}
			}),
#endif
			ctx
		);

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
	// A batch over the byte budget is cut between records, as an export of events is: the sizes are known, so no record is serialized again.
	private async Task<BulkResponse> ExportRecordsInPartsAsync(RecordBatch batch, long maxBytes, CancellationToken ctx)
	{
		var responses = new List<BulkResponse>(capacity: 4);
		var counts = new List<int>(capacity: 4);
		var ends = batch.Ends.ToArray();
		var from = 0;
		var partBytes = 0L;
		var start = 0;
		var keep = new bool[batch.Count];
		for (var i = 0; i <= ends.Length; i++)
		{
			var size = i < ends.Length ? ends[i] - from : 0;
			if (i < ends.Length && size > maxBytes && batch.Events is { } events)
				NotifyItemExceedsBytesBudget((TDocument)events[i], size);

			var last = i == ends.Length;
			if (last || (i > start && partBytes + size > maxBytes))
			{
				Array.Clear(keep, 0, keep.Length);
				for (var k = start; k < i; k++)
					keep[k] = true;
				var part = batch.Select(keep);
				responses.Add(await SendRecordsAsync(part, ctx).ConfigureAwait(false));
				counts.Add(i - start);
				start = i;
				partBytes = 0;
				if (last)
					break;
			}
			partBytes += size;
			from = ends[i];
		}
		return MergeSubBatchResponses(responses, counts);
	}
#endif

	/// <summary>
	/// What a bulk response says about each record, by position, as the channel decides it for events: a record is retried on a status in
	/// <see cref="RetryStatusCodes"/>, rejected on any other status that is not a success, and done otherwise.
	/// <para>A request that failed as a whole says nothing about its records. They are sent again, unless the status says they never will
	/// be accepted (a 4xx other than a 401, 403, 408 and 429), which rejects them all.</para>
	/// </summary>
	protected override void ClassifyRecords(BulkResponse response, RecordBatch batch, Span<RecordResult> results)
	{
		var details = response.ApiCallDetails;
		if (!details.HasSuccessfulStatusCode)
		{
			var status = details.HttpStatusCode ?? 0;
			var refused = status is >= 400 and < 500 and not (401 or 403 or 408 or 429);
			for (var i = 0; i < results.Length; i++)
				results[i] = refused ? RecordResult.Reject(status, ErrorOf(response.Error)) : RecordResult.Retry;
			return;
		}

		// the request asks for the errors flag, and the server answers false when every item succeeded: nothing to match
		if (AllItemsSucceeded(response))
		{
			for (var i = 0; i < results.Length; i++)
				results[i] = RecordResult.Done;
			return;
		}

		// ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
		var items = response.Items as IReadOnlyList<BulkResponseItem> ?? (response.Items == null ? [] : new List<BulkResponseItem>(response.Items));
		List<(TDocument, BulkResponseItem)>? rejected = Options.ServerRejectionCallback != null && batch.Events is not null ? [] : null;
		for (var i = 0; i < results.Length; i++)
		{
			// a record without an item was not answered: it is sent again
			if (i >= items.Count)
			{
				results[i] = RecordResult.Retry;
				continue;
			}
			var item = items[i];
			if (RetryStatusCodes.Contains(item.Status))
				results[i] = RecordResult.Retry;
			else if (item.Status < 200 || item.Status > 299)
			{
				results[i] = RecordResult.Reject(item.Status, ErrorOf(item.Error));
				rejected?.Add(((TDocument)batch.Events![i], item));
			}
			else
				results[i] = RecordResult.Done;
		}
		if (rejected is { Count: > 0 })
			Options.ServerRejectionCallback!(rejected);
	}

	/// <summary>A request that got no successful answer failed as a whole, which a spool reads as the destination being down.</summary>
	protected override bool IsRequestFailure(BulkResponse response) => !response.ApiCallDetails.HasSuccessfulStatusCode;

	// the error as the dead letter queue keeps it: the type and reason, as JSON
	private static ReadOnlyMemory<byte> ErrorOf(Elastic.Transport.Products.Elasticsearch.ErrorCause? error)
	{
		if (error is null)
			return default;
		using var buffer = new MemoryStream();
		using (var json = new Utf8JsonWriter(buffer))
		{
			json.WriteStartObject();
			json.WriteString("type", error.Type);
			json.WriteString("reason", error.Reason);
			json.WriteEndObject();
		}
		return buffer.ToArray();
	}
}
