// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.Logging;

/// <summary>
/// The events <see cref="ChannelOptionsLoggingExtensions.UseLogger{TEvent,TResponse}(Elastic.Channels.ChannelOptionsBase{TEvent,TResponse},ILogger)"/>
/// writes, by <see cref="EventId"/>. The ids and names do not change, so an alert or a filter can match on them.
/// <para>
/// The ids below <c>10</c> are the ones that say a document was lost or an export failed: <see cref="LogLevel.Warning"/> or <see cref="LogLevel.Error"/>.
/// Ids <c>10</c> to <c>19</c> follow an export and are <see cref="LogLevel.Debug"/>. Ids from <c>20</c> follow the machinery of the channel.
/// </para>
/// </summary>
public static class ChannelLogEvents
{
	/// <summary> An export threw, or the server answered a bulk request with an error status. <see cref="LogLevel.Error"/>, with the exception. </summary>
	public static readonly EventId ExportFailed = new(1, nameof(ExportFailed));

	/// <summary> Documents are going to be sent again after a backoff. <see cref="LogLevel.Warning"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportRetrying = new(2, nameof(ExportRetrying));

	/// <summary> The channel gave up on documents: they were retried as often as allowed, or the export threw and was not retried. <see cref="LogLevel.Error"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportGaveUp = new(3, nameof(ExportGaveUp));

	/// <summary> The server rejected documents and they are not retried. <see cref="LogLevel.Error"/>, fields <c>Count</c> and <c>FirstRejection</c>. </summary>
	public static readonly EventId ItemsRejected = new(4, nameof(ItemsRejected));

	/// <summary> The channel was disposed while accepted documents had not reached an end. <see cref="LogLevel.Error"/>, field <c>Count</c>. </summary>
	public static readonly EventId ItemsAbandoned = new(5, nameof(ItemsAbandoned));

	/// <summary> A document was dropped because the buffer is full, see <c>BufferOptions.BoundedChannelFullMode</c>. <see cref="LogLevel.Warning"/>. One event per document. </summary>
	public static readonly EventId ItemDropped = new(6, nameof(ItemDropped));

	/// <summary> A document is larger than the outbound buffer allows and is sent as a batch of its own. <see cref="LogLevel.Warning"/>, field <c>Bytes</c>. Not written on netstandard2.0. </summary>
	public static readonly EventId ItemTooLarge = new(7, nameof(ItemTooLarge));

	/// <summary> An attempt to export a batch starts. <see cref="LogLevel.Debug"/>, fields <c>Attempt</c> and <c>Count</c>. </summary>
	public static readonly EventId ExportAttempt = new(10, nameof(ExportAttempt));

	/// <summary> An export returned a response. <see cref="LogLevel.Debug"/>, fields <c>Count</c>, <c>ElapsedMilliseconds</c> (since the first write to the buffer) and <c>Bytes</c>. </summary>
	public static readonly EventId ExportResponse = new(11, nameof(ExportResponse));

	/// <summary> A batch is done, whatever the outcome. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId ExportDone = new(12, nameof(ExportDone));

	/// <summary> A response asked for documents to be sent again. <see cref="LogLevel.Debug"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportRetryable = new(13, nameof(ExportRetryable));

	/// <summary> The thread that reads the inbound buffer started. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId InboundStarted = new(20, nameof(InboundStarted));

	/// <summary> The thread that reads the outbound buffer started. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId OutboundStarted = new(21, nameof(OutboundStarted));

	/// <summary> The thread that reads the outbound buffer ended. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId OutboundExited = new(22, nameof(OutboundExited));

	/// <summary> The inbound buffer could not hand a batch to the outbound buffer. <see cref="LogLevel.Warning"/>. </summary>
	public static readonly EventId PublishToOutboundFailed = new(23, nameof(PublishToOutboundFailed));

	/// <summary> The inbound buffer handed a batch to the outbound buffer. <see cref="LogLevel.Trace"/>. </summary>
	public static readonly EventId PublishToOutbound = new(24, nameof(PublishToOutbound));

	/// <summary> A document was written to the inbound buffer. <see cref="LogLevel.Trace"/>. One event per document, only written when <see cref="LogLevel.Trace"/> was enabled when the logger was connected. </summary>
	public static readonly EventId PublishToInbound = new(25, nameof(PublishToInbound));

	/// <summary> A document was refused by the inbound buffer. <see cref="LogLevel.Trace"/>. One event per document, only written when <see cref="LogLevel.Trace"/> was enabled when the logger was connected. </summary>
	public static readonly EventId PublishToInboundFailed = new(26, nameof(PublishToInboundFailed));
}
