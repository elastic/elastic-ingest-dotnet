// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Channels;
using Elastic.Channels.Buffers;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.Logging;

/// <summary>
/// Connects the options of a channel to <see cref="ILogger"/>: one call sets the callbacks that say what the channel exports, retries,
/// rejects and loses. See <see cref="ChannelLogEvents"/> for what is written.
/// <para>
/// The callbacks you set before the call still run, after the log line is written. A callback you set after the call replaces the one
/// of the logger, so call this last, or chain by hand. Nothing an <see cref="ILogger"/> throws reaches the threads of the channel.
/// </para>
/// </summary>
public static class ChannelOptionsLoggingExtensions
{
	/// <summary>The category of the logger <see cref="UseLogger{TEvent,TResponse}(ChannelOptionsBase{TEvent,TResponse},ILoggerFactory,string?)"/> creates, followed by the name of the event type.</summary>
	public const string CategoryPrefix = "Elastic.Ingest.Channel.";

	/// <summary>
	/// Logs what the channel does to <paramref name="logger"/>. Documents the server rejected are logged by the overload for
	/// <see cref="ResponseItemsChannelOptionsBase{TEvent,TResponse,TBulkResponseItem}"/>, which is the one that applies to the channels of
	/// Elastic.Ingest.Elasticsearch.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="logger">Where the events go.</param>
	public static void UseLogger<TEvent, TResponse>(this ChannelOptionsBase<TEvent, TResponse> options, ILogger logger) =>
		Attach(NotNull(options, nameof(options)), NotNull(logger, nameof(logger)));

	/// <summary>
	/// Logs what the channel does to a logger of <paramref name="loggerFactory"/>, in the category
	/// <see cref="CategoryPrefix"/> followed by the name of <typeparamref name="TEvent"/>, so channels for different documents log apart.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="loggerFactory">Creates the logger.</param>
	/// <param name="categoryName">The category to use instead of the one made of the event type.</param>
	public static void UseLogger<TEvent, TResponse>(
		this ChannelOptionsBase<TEvent, TResponse> options,
		ILoggerFactory loggerFactory,
		string? categoryName = null
	) =>
		Attach(
			NotNull(options, nameof(options)),
			NotNull(loggerFactory, nameof(loggerFactory)).CreateLogger(categoryName ?? CategoryPrefix + typeof(TEvent).Name)
		);

	/// <summary>
	/// Logs what the channel does to <paramref name="logger"/>, and the documents the server rejected too.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="logger">Where the events go.</param>
	/// <param name="describeRejection">
	/// Says why the first rejected document was rejected, as <c>FirstRejection</c> of the <see cref="ChannelLogEvents.ItemsRejected"/> event.
	/// For the channels of Elastic.Ingest.Elasticsearch: <c>item => $"{item.Status} {item.Error?.Reason}"</c>.
	/// Left out, the field is empty.
	/// </param>
	public static void UseLogger<TEvent, TResponse, TBulkResponseItem>(
		this ResponseItemsChannelOptionsBase<TEvent, TResponse, TBulkResponseItem> options,
		ILogger logger,
		Func<TBulkResponseItem, string?>? describeRejection = null
	)
	{
		NotNull(options, nameof(options));
		NotNull(logger, nameof(logger));
		Attach(options, logger);
		AttachRejections(options, logger, describeRejection);
	}

	/// <summary>
	/// Logs what the channel does to a logger of <paramref name="loggerFactory"/>, and the documents the server rejected too.
	/// See <see cref="UseLogger{TEvent,TResponse}(ChannelOptionsBase{TEvent,TResponse},ILoggerFactory,string?)"/> for the category.
	/// </summary>
	/// <param name="options">The options of the channel, before the channel is created.</param>
	/// <param name="loggerFactory">Creates the logger.</param>
	/// <param name="describeRejection">Says why the first rejected document was rejected, see <see cref="UseLogger{TEvent,TResponse,TBulkResponseItem}(ResponseItemsChannelOptionsBase{TEvent,TResponse,TBulkResponseItem},ILogger,Func{TBulkResponseItem,string?})"/>.</param>
	/// <param name="categoryName">The category to use instead of the one made of the event type.</param>
	public static void UseLogger<TEvent, TResponse, TBulkResponseItem>(
		this ResponseItemsChannelOptionsBase<TEvent, TResponse, TBulkResponseItem> options,
		ILoggerFactory loggerFactory,
		Func<TBulkResponseItem, string?>? describeRejection = null,
		string? categoryName = null
	)
	{
		NotNull(options, nameof(options));
		var logger = NotNull(loggerFactory, nameof(loggerFactory)).CreateLogger(categoryName ?? CategoryPrefix + typeof(TEvent).Name);
		Attach(options, logger);
		AttachRejections(options, logger, describeRejection);
	}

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

	private static T NotNull<T>(T? value, string name) where T : class => value ?? throw new ArgumentNullException(name);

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
