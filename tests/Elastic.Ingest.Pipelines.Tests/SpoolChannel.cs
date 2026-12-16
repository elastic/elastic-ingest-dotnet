// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Ingest.Pipelines.Tests;

public sealed class SpoolResponse
{
	/// <summary>The request failed as a whole.</summary>
	public bool Failed { get; init; }

	/// <summary>Ids the destination refuses for good.</summary>
	public HashSet<int> Reject { get; init; } = [];

	/// <summary>Ids the destination asks to be sent again.</summary>
	public HashSet<int> Retry { get; init; } = [];
}

public sealed class SpoolOptions : ChannelOptionsBase<Item, SpoolResponse>;

/// <summary>One export of records: the ids in it, how many slices the body was in, and the bytes of the body.</summary>
public sealed record RecordExportCall(int[] Ids, int Slices, byte[] Body, bool Hot);

/// <summary>A channel that supports records: an event is the line <c>id\n</c>, and a test scripts what the destination answers.</summary>
public sealed class SpoolChannel : BufferedChannelBase<SpoolOptions, Item, SpoolResponse>
{
	private readonly Func<int[], CancellationToken, Task<SpoolResponse>> _answer;

	public SpoolChannel(SpoolOptions options, Func<int[], CancellationToken, Task<SpoolResponse>>? answer = null) : base(options) =>
		_answer = answer ?? ((_, _) => Task.FromResult(new SpoolResponse()));

	public ConcurrentQueue<RecordExportCall> Calls { get; } = new();

	protected override bool SupportsRecords => true;

	// the pull path of a channel does not use the spool
	protected override Task<SpoolResponse> ExportAsync(ArraySegment<Item> buffer, CancellationToken ctx = default) =>
		_answer(buffer.Select(i => i.Id).ToArray(), ctx);

	protected override void WriteRecord(Item item, IBufferWriter<byte> writer)
	{
		var bytes = Encoding.ASCII.GetBytes($"{item.Id}\n");
		bytes.CopyTo(writer.GetSpan(bytes.Length));
		writer.Advance(bytes.Length);
	}

	protected override async Task<SpoolResponse> ExportRecordsAsync(RecordBatch batch, CancellationToken ctx = default)
	{
		var ids = Enumerable.Range(0, batch.Count).Select(i => Id(batch.Record(i))).ToArray();
		var slices = 0;
		foreach (var _ in batch.Body)
			slices++;
		Calls.Enqueue(new RecordExportCall(ids, slices, Bytes(batch.Body), batch.Events is not null));
		return await _answer(ids, ctx).ConfigureAwait(false);
	}

	protected override void ClassifyRecords(SpoolResponse response, RecordBatch batch, Span<RecordResult> results)
	{
		for (var i = 0; i < batch.Count; i++)
		{
			var id = Id(batch.Record(i));
			results[i] = response.Failed || response.Retry.Contains(id) ? RecordResult.Retry
				: response.Reject.Contains(id) ? RecordResult.Reject(400, Encoding.ASCII.GetBytes("{\"error\":\"no\"}"))
				: RecordResult.Done;
		}
	}

	protected override bool IsRequestFailure(SpoolResponse response) => response.Failed;

	public static byte[] Bytes(ReadOnlySequence<byte> sequence) => BuffersExtensions.ToArray(sequence);

	public static int Id(ReadOnlySequence<byte> record) => int.Parse(Encoding.ASCII.GetString(Bytes(record)).Trim(), CultureInfo.InvariantCulture);

	public static int IdOf(byte[] record) => int.Parse(Encoding.ASCII.GetString(record).Trim(), CultureInfo.InvariantCulture);

	public static SpoolOptions Opts(IChannelSpool? spool, int outbound = 5, int? concurrency = 2, int maxRetries = 2) =>
		new()
		{
			DisableDiagnostics = true,
			BufferOptions = new BufferOptions
			{
				InboundBufferMaxSize = 1000,
				OutboundBufferMaxSize = outbound,
				ExportMaxConcurrency = concurrency,
				ExportMaxRetries = maxRetries,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
				OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(50),
				Spool = spool
			}
		};
}
