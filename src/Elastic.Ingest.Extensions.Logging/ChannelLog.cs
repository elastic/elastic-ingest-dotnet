// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.Logging;

// Source generated: no boxing of the arguments and no formatting of a message nobody reads. The ids and names are the ones of ChannelLogEvents.
internal static partial class ChannelLog
{
	[LoggerMessage(EventId = 1, EventName = nameof(ChannelLogEvents.ExportFailed), Level = LogLevel.Error, Message = "Export failed")]
	public static partial void ExportFailed(ILogger logger, Exception exception);

	[LoggerMessage(EventId = 2, EventName = nameof(ChannelLogEvents.ExportRetrying), Level = LogLevel.Warning, Message = "Retrying {Count} documents")]
	public static partial void ExportRetrying(ILogger logger, int count);

	[LoggerMessage(EventId = 3, EventName = nameof(ChannelLogEvents.ExportGaveUp), Level = LogLevel.Error, Message = "Gave up on {Count} documents")]
	public static partial void ExportGaveUp(ILogger logger, int count);

	[LoggerMessage(EventId = 4, EventName = nameof(
		ChannelLogEvents.ItemsRejected
	), Level = LogLevel.Error, Message = "The server rejected {Count} documents, first rejection: {FirstRejection}")]
	public static partial void ItemsRejected(ILogger logger, int count, string? firstRejection);

	[LoggerMessage(EventId = 5, EventName = nameof(
		ChannelLogEvents.ItemsAbandoned
	), Level = LogLevel.Error, Message = "{Count} documents were lost: the channel was disposed before they reached an end")]
	public static partial void ItemsAbandoned(ILogger logger, long count);

	[LoggerMessage(EventId = 6, EventName = nameof(
		ChannelLogEvents.ItemDropped
	), Level = LogLevel.Warning, Message = "A document was dropped: the buffer is full")]
	public static partial void ItemDropped(ILogger logger);

	[LoggerMessage(EventId = 7, EventName = nameof(
		ChannelLogEvents.ItemTooLarge
	), Level = LogLevel.Warning, Message = "A document of {Bytes} bytes is larger than the outbound buffer allows and is sent on its own")]
	public static partial void ItemTooLarge(ILogger logger, long bytes);

	[LoggerMessage(EventId = 10, EventName = nameof(
		ChannelLogEvents.ExportAttempt
	), Level = LogLevel.Debug, Message = "Export attempt {Attempt} of {Count} documents")]
	public static partial void ExportAttempt(ILogger logger, int attempt, int count);

	[LoggerMessage(EventId = 11, EventName = nameof(
		ChannelLogEvents.ExportResponse
	), Level = LogLevel.Debug, Message = "Export of {Count} documents answered after {ElapsedMilliseconds} ms in the buffer, {Bytes} bytes")]
	public static partial void ExportResponse(ILogger logger, int count, double elapsedMilliseconds, long bytes);

	[LoggerMessage(EventId = 12, EventName = nameof(ChannelLogEvents.ExportDone), Level = LogLevel.Debug, Message = "A batch is done")]
	public static partial void ExportDone(ILogger logger);

	[LoggerMessage(EventId = 13, EventName = nameof(
		ChannelLogEvents.ExportRetryable
	), Level = LogLevel.Debug, Message = "{Count} documents need to be sent again")]
	public static partial void ExportRetryable(ILogger logger, int count);

	[LoggerMessage(EventId = 20, EventName = nameof(ChannelLogEvents.InboundStarted), Level = LogLevel.Debug, Message = "The inbound buffer reader started")]
	public static partial void InboundStarted(ILogger logger);

	[LoggerMessage(EventId = 21, EventName = nameof(ChannelLogEvents.OutboundStarted), Level = LogLevel.Debug, Message = "The outbound buffer reader started")]
	public static partial void OutboundStarted(ILogger logger);

	[LoggerMessage(EventId = 22, EventName = nameof(ChannelLogEvents.OutboundExited), Level = LogLevel.Debug, Message = "The outbound buffer reader ended")]
	public static partial void OutboundExited(ILogger logger);

	[LoggerMessage(EventId = 23, EventName = nameof(
		ChannelLogEvents.PublishToOutboundFailed
	), Level = LogLevel.Warning, Message = "The inbound buffer could not hand a batch to the outbound buffer")]
	public static partial void PublishToOutboundFailed(ILogger logger);

	[LoggerMessage(EventId = 24, EventName = nameof(
		ChannelLogEvents.PublishToOutbound
	), Level = LogLevel.Trace, Message = "The inbound buffer handed a batch to the outbound buffer")]
	public static partial void PublishToOutbound(ILogger logger);

	[LoggerMessage(EventId = 25, EventName = nameof(
		ChannelLogEvents.PublishToInbound
	), Level = LogLevel.Trace, Message = "A document was written to the inbound buffer")]
	public static partial void PublishToInbound(ILogger logger);

	[LoggerMessage(EventId = 26, EventName = nameof(
		ChannelLogEvents.PublishToInboundFailed
	), Level = LogLevel.Trace, Message = "A document was refused by the inbound buffer")]
	public static partial void PublishToInboundFailed(ILogger logger);
}
