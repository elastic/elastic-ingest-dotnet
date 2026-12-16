// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Buffers;
using System.Text;
using Elastic.Channels;
using Elastic.Channels.Spool;

namespace Elastic.Ingest.Pipelines.Example;

public sealed class LogEvent
{
	public string Level { get; set; } = "";
	public string Message { get; set; } = "";
	public string? Source { get; set; }
}

public sealed class SinkResponse
{
	/// <summary>The request failed as a whole: the destination is down.</summary>
	public bool Failed { get; init; }
}

public sealed class SinkOptions : ChannelOptionsBase<LogEvent, SinkResponse>;

/// <summary>
/// Any channel can be an output. This one counts, and says the request failed while it is told the destination is down. It supports records, so it can be
/// given a spool: an event is written as a line, and a batch that is not delivered stays on disk.
/// </summary>
public sealed class SinkChannel(SinkOptions options, Func<bool> isDown, Action<int> delivered) : BufferedChannelBase<SinkOptions, LogEvent, SinkResponse>(options)
{
	protected override bool SupportsRecords => true;

	protected override Task<SinkResponse> ExportAsync(ArraySegment<LogEvent> buffer, CancellationToken ctx = default)
	{
		delivered(buffer.Count);
		return Task.FromResult(new SinkResponse());
	}

	protected override void WriteRecord(LogEvent item, IBufferWriter<byte> writer)
	{
		var bytes = Encoding.UTF8.GetBytes(item.Message.Replace('\n', ' ') + "\n");
		bytes.CopyTo(writer.GetSpan(bytes.Length));
		writer.Advance(bytes.Length);
	}

	protected override Task<SinkResponse> ExportRecordsAsync(RecordBatch batch, CancellationToken ctx = default)
	{
		if (isDown())
			return Task.FromResult(new SinkResponse { Failed = true });
		delivered(batch.Count);
		return Task.FromResult(new SinkResponse());
	}

	protected override void ClassifyRecords(SinkResponse response, RecordBatch batch, Span<RecordResult> results)
	{
		for (var i = 0; i < batch.Count; i++)
			results[i] = response.Failed ? RecordResult.Retry : RecordResult.Done;
	}

	protected override bool IsRequestFailure(SinkResponse response) => response.Failed;
}
