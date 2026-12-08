// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.DependencyInjection;

// Source generated: no boxing of the arguments and no formatting of a message nobody reads. The ids and names are the ones of the EventId fields of ChannelLoggingExtensions: a test checks that they agree.
internal static partial class ChannelLog
{
	[LoggerMessage(EventId = 1001, EventName = "ExportFailed", Level = LogLevel.Error, Message = "Export failed")]
	public static partial void ExportFailed(ILogger logger, Exception exception);

	[LoggerMessage(EventId = 1002, EventName = "ExportRetrying", Level = LogLevel.Warning, Message = "Retrying {Count} documents")]
	public static partial void ExportRetrying(ILogger logger, int count);

	[LoggerMessage(EventId = 1003, EventName = "ExportGaveUp", Level = LogLevel.Error, Message = "Gave up on {Count} documents")]
	public static partial void ExportGaveUp(ILogger logger, int count);

	[LoggerMessage(EventId = 1004, EventName = "ItemsRejected", Level = LogLevel.Error, Message = "The server rejected {Count} documents, first rejection: {FirstRejection}")]
	public static partial void ItemsRejected(ILogger logger, int count, string? firstRejection);

	[LoggerMessage(EventId = 1005, EventName = "ItemsAbandoned", Level = LogLevel.Error, Message = "{Count} documents were lost: the channel was disposed before they reached an end")]
	public static partial void ItemsAbandoned(ILogger logger, long count);

	[LoggerMessage(EventId = 1006, EventName = "ItemDropped", Level = LogLevel.Warning, Message = "A document was dropped: the buffer is full")]
	public static partial void ItemDropped(ILogger logger);

	[LoggerMessage(EventId = 1007, EventName = "ItemTooLarge", Level = LogLevel.Warning, Message = "A document of {Bytes} bytes is larger than the outbound buffer allows and is sent on its own")]
	public static partial void ItemTooLarge(ILogger logger, long bytes);

	[LoggerMessage(EventId = 1010, EventName = "ExportAttempt", Level = LogLevel.Debug, Message = "Export attempt {Attempt} of {Count} documents")]
	public static partial void ExportAttempt(ILogger logger, int attempt, int count);

	[LoggerMessage(EventId = 1011, EventName = "ExportResponse", Level = LogLevel.Debug, Message = "Export of {Count} documents answered after {ElapsedMilliseconds} ms in the buffer, {Bytes} bytes")]
	public static partial void ExportResponse(ILogger logger, int count, double elapsedMilliseconds, long bytes);

	[LoggerMessage(EventId = 1012, EventName = "ExportDone", Level = LogLevel.Debug, Message = "A batch is done")]
	public static partial void ExportDone(ILogger logger);

	[LoggerMessage(EventId = 1013, EventName = "ExportRetryable", Level = LogLevel.Debug, Message = "{Count} documents need to be sent again")]
	public static partial void ExportRetryable(ILogger logger, int count);

	[LoggerMessage(EventId = 1020, EventName = "InboundStarted", Level = LogLevel.Debug, Message = "The inbound buffer reader started")]
	public static partial void InboundStarted(ILogger logger);

	[LoggerMessage(EventId = 1021, EventName = "OutboundStarted", Level = LogLevel.Debug, Message = "The outbound buffer reader started")]
	public static partial void OutboundStarted(ILogger logger);

	[LoggerMessage(EventId = 1022, EventName = "OutboundExited", Level = LogLevel.Debug, Message = "The outbound buffer reader ended")]
	public static partial void OutboundExited(ILogger logger);

	[LoggerMessage(EventId = 1023, EventName = "PublishToOutboundFailed", Level = LogLevel.Warning, Message = "The inbound buffer could not hand a batch to the outbound buffer")]
	public static partial void PublishToOutboundFailed(ILogger logger);

	[LoggerMessage(EventId = 1024, EventName = "PublishToOutbound", Level = LogLevel.Trace, Message = "The inbound buffer handed a batch to the outbound buffer")]
	public static partial void PublishToOutbound(ILogger logger);

	[LoggerMessage(EventId = 1025, EventName = "PublishToInbound", Level = LogLevel.Trace, Message = "A document was written to the inbound buffer")]
	public static partial void PublishToInbound(ILogger logger);

	[LoggerMessage(EventId = 1026, EventName = "PublishToInboundFailed", Level = LogLevel.Trace, Message = "A document was refused by the inbound buffer")]
	public static partial void PublishToInboundFailed(ILogger logger);
}
