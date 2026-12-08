// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.Serialization;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>
/// Sends what a channel reports through its callbacks to an <see cref="ILogger"/>: what it exports, retries, rejects and loses.
/// <para>
/// The event ids start at <c>1001</c> so they do not meet those of <c>Elastic.Transport</c>'s <c>LogWith</c> (<c>1</c> to <c>3</c>), and the
/// category is <see cref="LoggerCategory"/> where the transport's is <c>Elastic.Transport</c>, so both can write to one logger without a clash.
/// </para>
/// <para>
/// The callbacks you set before <c>LogWith</c> still run, after the log line is written. A callback you set after the call replaces the one of
/// the logger, so call it last. Nothing an <see cref="ILogger"/> throws reaches the threads of the channel. A level that is off costs a level check
/// and no allocation.
/// </para>
/// </summary>
public static class ChannelLoggingExtensions
{
	/// <summary>
	/// The logger category that channels log to. The overloads that take an <see cref="ILoggerFactory"/> append a dot and the name of the document
	/// type, so channels for different documents log apart and one filter on <c>Elastic.Ingest</c> still covers all of them.
	/// </summary>
	public const string LoggerCategory = "Elastic.Ingest";

	/// <summary> An export threw, or the server answered a bulk request with an error status. <see cref="LogLevel.Error"/>, with the exception. </summary>
	public static readonly EventId ExportFailedEventId = new(1001, "ExportFailed");

	/// <summary> Documents are going to be sent again after a backoff. <see cref="LogLevel.Warning"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportRetryingEventId = new(1002, "ExportRetrying");

	/// <summary> The channel gave up on documents: they were retried as often as allowed, or the export threw and was not retried. <see cref="LogLevel.Error"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportGaveUpEventId = new(1003, "ExportGaveUp");

	/// <summary> The server rejected documents and they are not retried. <see cref="LogLevel.Error"/>, fields <c>Count</c> and <c>FirstRejection</c>. </summary>
	public static readonly EventId ItemsRejectedEventId = new(1004, "ItemsRejected");

	/// <summary> The channel was disposed while accepted documents had not reached an end. <see cref="LogLevel.Error"/>, field <c>Count</c>. </summary>
	public static readonly EventId ItemsAbandonedEventId = new(1005, "ItemsAbandoned");

	/// <summary> A document was dropped because the buffer is full, see <c>BufferOptions.BoundedChannelFullMode</c>. <see cref="LogLevel.Warning"/>. One event per document. </summary>
	public static readonly EventId ItemDroppedEventId = new(1006, "ItemDropped");

	/// <summary> A document is larger than the outbound buffer allows and is sent as a batch of its own. <see cref="LogLevel.Warning"/>, field <c>Bytes</c>. Not written on netstandard2.0. </summary>
	public static readonly EventId ItemTooLargeEventId = new(1007, "ItemTooLarge");

	/// <summary> An attempt to export a batch starts. <see cref="LogLevel.Debug"/>, fields <c>Attempt</c> and <c>Count</c>. </summary>
	public static readonly EventId ExportAttemptEventId = new(1010, "ExportAttempt");

	/// <summary> An export returned a response. <see cref="LogLevel.Debug"/>, fields <c>Count</c>, <c>ElapsedMilliseconds</c> (since the first write to the buffer) and <c>Bytes</c>. </summary>
	public static readonly EventId ExportResponseEventId = new(1011, "ExportResponse");

	/// <summary> A batch is done, whatever the outcome. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId ExportDoneEventId = new(1012, "ExportDone");

	/// <summary> A response asked for documents to be sent again. <see cref="LogLevel.Debug"/>, field <c>Count</c>. </summary>
	public static readonly EventId ExportRetryableEventId = new(1013, "ExportRetryable");

	/// <summary> The thread that reads the inbound buffer started. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId InboundStartedEventId = new(1020, "InboundStarted");

	/// <summary> The thread that reads the outbound buffer started. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId OutboundStartedEventId = new(1021, "OutboundStarted");

	/// <summary> The thread that reads the outbound buffer ended. <see cref="LogLevel.Debug"/>. </summary>
	public static readonly EventId OutboundExitedEventId = new(1022, "OutboundExited");

	/// <summary> The inbound buffer could not hand a batch to the outbound buffer. <see cref="LogLevel.Warning"/>. </summary>
	public static readonly EventId PublishToOutboundFailedEventId = new(1023, "PublishToOutboundFailed");

	/// <summary> The inbound buffer handed a batch to the outbound buffer. <see cref="LogLevel.Trace"/>. </summary>
	public static readonly EventId PublishToOutboundEventId = new(1024, "PublishToOutbound");

	/// <summary> A document was written to the inbound buffer. <see cref="LogLevel.Trace"/>. One event per document, only written when <see cref="LogLevel.Trace"/> was enabled when the logger was connected. </summary>
	public static readonly EventId PublishToInboundEventId = new(1025, "PublishToInbound");

	/// <summary> A document was refused by the inbound buffer. <see cref="LogLevel.Trace"/>. One event per document, only written when <see cref="LogLevel.Trace"/> was enabled when the logger was connected. </summary>
	public static readonly EventId PublishToInboundFailedEventId = new(1026, "PublishToInboundFailed");

	/// <summary>
	/// Logs what the channel does to <paramref name="logger"/>. Documents the server rejected are logged by the overloads for
	/// <see cref="ResponseItemsChannelOptionsBase{TEvent,TResponse,TBulkResponseItem}"/> and for the options of the Elasticsearch channels.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="logger">Where the entries go.</param>
	public static void LogWith<TEvent, TResponse>(this ChannelOptionsBase<TEvent, TResponse> options, ILogger logger) =>
		Attach(Guard.NotNull(options, nameof(options)), Guard.NotNull(logger, nameof(logger)));

	/// <summary>
	/// Logs what the channel does to a logger of <paramref name="loggerFactory"/>, in the category <see cref="LoggerCategory"/>, a dot and the name of
	/// <typeparamref name="TEvent"/>.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="loggerFactory">Creates the logger.</param>
	/// <param name="categoryName">The category to use instead of the one made of the event type.</param>
	public static void LogWith<TEvent, TResponse>(
		this ChannelOptionsBase<TEvent, TResponse> options,
		ILoggerFactory loggerFactory,
		string? categoryName = null
	) => Attach(Guard.NotNull(options, nameof(options)), CreateLogger<TEvent>(loggerFactory, categoryName));

	/// <summary> Logs what the channel does to <paramref name="logger"/>, and the documents the server rejected too. </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="logger">Where the entries go.</param>
	/// <param name="describeRejection">
	/// Says why the first rejected document was rejected, as <c>FirstRejection</c> of the <see cref="ItemsRejectedEventId"/> entry. Left out, the field is empty.
	/// </param>
	public static void LogWith<TEvent, TResponse, TBulkResponseItem>(
		this ResponseItemsChannelOptionsBase<TEvent, TResponse, TBulkResponseItem> options,
		ILogger logger,
		Func<TBulkResponseItem, string?>? describeRejection = null
	)
	{
		Guard.NotNull(options, nameof(options));
		Guard.NotNull(logger, nameof(logger));
		Attach(options, logger);
		AttachRejections(options, logger, describeRejection);
	}

	/// <summary>
	/// Logs what the channel does to a logger of <paramref name="loggerFactory"/>, and the documents the server rejected too.
	/// See <see cref="LogWith{TEvent,TResponse}(ChannelOptionsBase{TEvent,TResponse},ILoggerFactory,string?)"/> for the category.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="loggerFactory">Creates the logger.</param>
	/// <param name="describeRejection">Says why the first rejected document was rejected, see <see cref="LogWith{TEvent,TResponse,TBulkResponseItem}(ResponseItemsChannelOptionsBase{TEvent,TResponse,TBulkResponseItem},ILogger,Func{TBulkResponseItem,string?})"/>.</param>
	/// <param name="categoryName">The category to use instead of the one made of the event type.</param>
	public static void LogWith<TEvent, TResponse, TBulkResponseItem>(
		this ResponseItemsChannelOptionsBase<TEvent, TResponse, TBulkResponseItem> options,
		ILoggerFactory loggerFactory,
		Func<TBulkResponseItem, string?>? describeRejection = null,
		string? categoryName = null
	)
	{
		Guard.NotNull(options, nameof(options));
		var logger = CreateLogger<TEvent>(loggerFactory, categoryName);
		Attach(options, logger);
		AttachRejections(options, logger, describeRejection);
	}

	/// <summary>
	/// Logs what an Elasticsearch channel does to <paramref name="logger"/>, and the documents Elasticsearch rejected, with the status and the reason
	/// of the first one as <c>FirstRejection</c>.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="logger">Where the entries go.</param>
	public static void LogWith<TEvent>(this IngestChannelOptionsBase<TEvent> options, ILogger logger)
	{
		Guard.NotNull(options, nameof(options));
		Guard.NotNull(logger, nameof(logger));
		Attach(options, logger);
		AttachRejections(options, logger, DescribeBulkRejection);
	}

	/// <summary>
	/// Logs what an Elasticsearch channel does to a logger of <paramref name="loggerFactory"/>, and the documents Elasticsearch rejected, with the status
	/// and the reason of the first one as <c>FirstRejection</c>. See <see cref="LogWith{TEvent,TResponse}(ChannelOptionsBase{TEvent,TResponse},ILoggerFactory,string?)"/> for the category.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="loggerFactory">Creates the logger.</param>
	/// <param name="categoryName">The category to use instead of the one made of the event type.</param>
	public static void LogWith<TEvent>(this IngestChannelOptionsBase<TEvent> options, ILoggerFactory loggerFactory, string? categoryName = null)
	{
		Guard.NotNull(options, nameof(options));
		var logger = CreateLogger<TEvent>(loggerFactory, categoryName);
		Attach(options, logger);
		AttachRejections(options, logger, DescribeBulkRejection);
	}

	internal static string? DescribeBulkRejection(BulkResponseItem item) =>
		item.Error is null ? item.Status.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{item.Status} {item.Error.Type}: {item.Error.Reason}";

	private static ILogger CreateLogger<TEvent>(ILoggerFactory loggerFactory, string? categoryName) =>
		Guard.NotNull(loggerFactory, nameof(loggerFactory)).CreateLogger(categoryName ?? LoggerCategory + "." + typeof(TEvent).Name);

	private static void AttachRejections<TEvent, TResponse, TBulkResponseItem>(
		ResponseItemsChannelOptionsBase<TEvent, TResponse, TBulkResponseItem> options,
		ILogger logger,
		Func<TBulkResponseItem, string?>? describe
	)
	{
		var existing = options.ServerRejectionCallback;
		options.ServerRejectionCallback = rejected =>
		{
			Safe(() =>
			{
				string? first = null;
				if (describe != null && rejected.Count > 0)
					first = describe(rejected[0].Item2);
				ChannelLog.ItemsRejected(logger, rejected.Count, first);
			});
			existing?.Invoke(rejected);
		};
	}

	private static void Attach<TEvent, TResponse>(ChannelOptionsBase<TEvent, TResponse> options, ILogger logger)
	{
		var exportException = options.ExportExceptionCallback;
		options.ExportExceptionCallback = e =>
		{
			Safe(() => ChannelLog.ExportFailed(logger, e));
			exportException?.Invoke(e);
		};

		var retry = options.ExportRetryCallback;
		options.ExportRetryCallback = items =>
		{
			Safe(() => ChannelLog.ExportRetrying(logger, items.Count));
			retry?.Invoke(items);
		};

		var maxRetries = options.ExportMaxRetriesCallback;
		options.ExportMaxRetriesCallback = items =>
		{
			Safe(() => ChannelLog.ExportGaveUp(logger, items.Count));
			maxRetries?.Invoke(items);
		};

		var abandoned = options.ItemsAbandonedCallback;
		options.ItemsAbandonedCallback = count =>
		{
			Safe(() => ChannelLog.ItemsAbandoned(logger, count));
			abandoned?.Invoke(count);
		};

		var dropped = options.BufferItemDropped;
		options.BufferItemDropped = item =>
		{
			Safe(() => ChannelLog.ItemDropped(logger));
			dropped?.Invoke(item);
		};

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
		var tooLarge = options.ItemExceedsBytesBudgetCallback;
		options.ItemExceedsBytesBudgetCallback = (item, bytes) =>
		{
			Safe(() => ChannelLog.ItemTooLarge(logger, bytes));
			tooLarge?.Invoke(item, bytes);
		};
#endif

		var attempt = options.ExportItemsAttemptCallback;
		options.ExportItemsAttemptCallback = (number, count) =>
		{
			Safe(() => ChannelLog.ExportAttempt(logger, number, count));
			attempt?.Invoke(number, count);
		};

		var response = options.ExportResponseCallback;
		options.ExportResponseCallback = (r, buffer) =>
		{
			Safe(() => ChannelLog.ExportResponse(logger, buffer.Count, buffer.DurationSinceFirstWrite?.TotalMilliseconds ?? 0, buffer.EstimatedBytes));
			response?.Invoke(r, buffer);
		};

		Chain(options.ExportBufferCallback, () => ChannelLog.ExportDone(logger), a => options.ExportBufferCallback = a);

		var retryable = options.ExportRetryableCountCallback;
		options.ExportRetryableCountCallback = count =>
		{
			Safe(() => ChannelLog.ExportRetryable(logger, count));
			retryable?.Invoke(count);
		};

		Chain(options.InboundChannelStartedCallback, () => ChannelLog.InboundStarted(logger), a => options.InboundChannelStartedCallback = a);
		Chain(options.OutboundChannelStartedCallback, () => ChannelLog.OutboundStarted(logger), a => options.OutboundChannelStartedCallback = a);
		Chain(options.OutboundChannelExitedCallback, () => ChannelLog.OutboundExited(logger), a => options.OutboundChannelExitedCallback = a);
		Chain(
			options.PublishToOutboundChannelFailureCallback,
			() => ChannelLog.PublishToOutboundFailed(logger),
			a => options.PublishToOutboundChannelFailureCallback = a
		);

		// These run once per document or per batch. A callback that only a verbose logger reads is not worth a delegate call on every write,
		// so they are connected when Trace is enabled for the logger, which is decided here, not on every call.
		if (logger.IsEnabled(LogLevel.Trace))
		{
			Chain(options.PublishToOutboundChannelCallback, () => ChannelLog.PublishToOutbound(logger), a => options.PublishToOutboundChannelCallback = a);
			Chain(options.PublishToInboundChannelCallback, () => ChannelLog.PublishToInbound(logger), a => options.PublishToInboundChannelCallback = a);
			Chain(
				options.PublishToInboundChannelFailureCallback,
				() => ChannelLog.PublishToInboundFailed(logger),
				a => options.PublishToInboundChannelFailureCallback = a
			);
		}
	}

	private static void Chain(Action? existing, Action log, Action<Action> assign) =>
		assign(() =>
		{
			Safe(log);
			existing?.Invoke();
		});

	// A logger that throws must not take the thread of the channel down with it: the callbacks run on the export loop.
	private static void Safe(Action log)
	{
		try
		{
			log();
		}
		catch (Exception)
		{
			// the callback of the user that comes next still runs
		}
	}
}
