// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Channels.Tests;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>What <c>LogWith</c> writes for each way an export can end, by event id, level and field.</summary>
public class LogWithTests
{
	private static async Task DrainAsync(ScriptedChannel channel, int items)
	{
		for (var i = 0; i < items; i++)
			channel.TryWrite(new Item(i)).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();
	}

	[Test]
	public async Task AnExportThatThrowsLogsTheExceptionAndTheDocumentsItGaveUpOn()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts();
		options.LogWith(logger);
		var boom = new InvalidOperationException("boom");
		using var channel = new ScriptedChannel(options, (_, _, _) => throw boom);

		await DrainAsync(channel, 4).ConfigureAwait(false);

		var failed = logger.Of(ChannelLoggingExtensions.ExportFailedEventId).Should().ContainSingle().Which;
		failed.Level.Should().Be(LogLevel.Error);
		failed.Exception.Should().BeSameAs(boom);
		var gaveUp = logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().ContainSingle().Which;
		gaveUp.Level.Should().Be(LogLevel.Error);
		gaveUp.Field<int>("Count").Should().Be(4);
	}

	[Test]
	public async Task DocumentsThatAreSentAgainAreLoggedAsWarningsAndTheAttemptsAsDebug()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts();
		options.LogWith(logger);
		// the server asks for document 1 again on the first attempt only
		using var channel = new ScriptedChannel(options, (n, _, _) => Task.FromResult(new Response { Retry = n == 1 ? [1] : [] }));

		await DrainAsync(channel, 3).ConfigureAwait(false);

		var retrying = logger.Of(ChannelLoggingExtensions.ExportRetryingEventId).Should().ContainSingle().Which;
		retrying.Level.Should().Be(LogLevel.Warning);
		retrying.Field<int>("Count").Should().Be(1);
		logger.Of(ChannelLoggingExtensions.ExportRetryableEventId).Should().ContainSingle().Which.Field<int>("Count").Should().Be(1);
		var attempts = logger.Of(ChannelLoggingExtensions.ExportAttemptEventId);
		attempts.Should().HaveCount(2);
		attempts.Select(a => a.Level).Should().OnlyContain(l => l == LogLevel.Debug);
		attempts.Select(a => a.Field<int>("Attempt")).Should().Equal(0, 1);
		logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().BeEmpty();
		logger.Errors.Should().BeEmpty("everything was stored in the end");
	}

	[Test]
	public async Task DocumentsThatWereRetriedAsOftenAsAllowedAreLoggedAsGivenUp()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts(maxRetries: 2);
		options.LogWith(logger);
		using var channel = new ScriptedChannel(options, (_, _, _) => Task.FromResult(new Response { RetryWhole = true }));

		await DrainAsync(channel, 5).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.ExportRetryingEventId).Should().HaveCount(2);
		logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().ContainSingle().Which.Field<int>("Count").Should().Be(5);
	}

	[Test]
	public async Task AChannelThatIsDisposedWithDocumentsInFlightLogsHowManyWereLost()
	{
		var logger = new RecordingLogger();
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var options = ScriptedChannel.Opts(inbound: 100, outbound: 5, lifetime: TimeSpan.FromHours(1));
		// The channel's own count of what it abandoned depends on how far the documents had moved; the log must say what the callback says.
		long reported = -1;
		options.ItemsAbandonedCallback = n => reported = n;
		options.LogWith(logger);
		var channel = new ScriptedChannel(options, async (_, _, ct) =>
		{
			await release.Task.WaitAsync(ct).ConfigureAwait(false);
			return new Response();
		});
		for (var i = 0; i < 12; i++)
			channel.TryWrite(new Item(i)).Should().BeTrue();

		await Task.Run(channel.Dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		release.TrySetResult(true);

		var abandoned = logger.Of(ChannelLoggingExtensions.ItemsAbandonedEventId).Should().ContainSingle().Which;
		abandoned.Level.Should().Be(LogLevel.Error);
		reported.Should().BeGreaterThan(0);
		abandoned.Field<long>("Count").Should().Be(reported);
	}

	[Test]
	public async Task ADrainedChannelThatIsDisposedLogsNoLoss()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts();
		options.LogWith(logger);
		var channel = new ScriptedChannel(options);
		await DrainAsync(channel, 6).ConfigureAwait(false);
		channel.Dispose();

		logger.Of(ChannelLoggingExtensions.ItemsAbandonedEventId).Should().BeEmpty();
		logger.Errors.Should().BeEmpty();
	}

	[Test]
	public async Task DocumentsTheServerRejectedAreLoggedWithTheReasonOfTheFirst()
	{
		var logger = new RecordingLogger();
		var options = BulkChannel.Opts();
		options.LogWith(logger, item => $"status {item.Status}");
		// 1 and 3 are rejected (400), the rest is stored
		using var channel = new BulkChannel(options, id => id is 1 or 3 ? 400 : 201);

		for (var i = 0; i < 5; i++)
			channel.TryWrite(new Doc(i)).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();

		var rejected = logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle().Which;
		rejected.Level.Should().Be(LogLevel.Error);
		rejected.Field<int>("Count").Should().Be(2);
		rejected.Field<string>("FirstRejection").Should().Be("status 400");
	}

	[Test]
	public async Task RejectionsWithoutADescriptionStillCount()
	{
		var logger = new RecordingLogger();
		var options = BulkChannel.Opts();
		options.LogWith(logger);
		using var channel = new BulkChannel(options, _ => 400);

		for (var i = 0; i < 3; i++)
			channel.TryWrite(new Doc(i)).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();

		var rejected = logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle().Which;
		rejected.Field<int>("Count").Should().Be(3);
		rejected.Fields["FirstRejection"].Should().BeNull();
	}

	[Test]
	public void ADocumentThatIsDroppedBecauseTheBufferIsFullIsALoggedWarning()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts(inbound: 1, outbound: 1, lifetime: TimeSpan.FromHours(1));
		options.BufferOptions.BoundedChannelFullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite;
		options.LogWith(logger);
		options.BufferItemDropped.Should().NotBeNull();

		options.BufferItemDropped!(new Item(1));

		var dropped = logger.Of(ChannelLoggingExtensions.ItemDroppedEventId).Should().ContainSingle().Which;
		dropped.Level.Should().Be(LogLevel.Warning);
	}

	[Test]
	public void TheLoggerOfAFactoryHasACategoryPerDocumentTypeOrTheOneYouGive()
	{
		var factory = new RecordingFactory();
		ScriptedChannel.Opts().LogWith(factory);
		factory.LastCategory.Should().Be("Elastic.Ingest.Item");

		ScriptedChannel.Opts().LogWith(factory, "My.Category");
		factory.LastCategory.Should().Be("My.Category");

		BulkChannel.Opts().LogWith(factory);
		factory.LastCategory.Should().Be("Elastic.Ingest.Doc");

		BulkChannel.Opts().LogWith(factory, categoryName: "Other");
		factory.LastCategory.Should().Be("Other");
	}

	[Test]
	public async Task TheLoggerOfAFactoryReceivesTheEvents()
	{
		var factory = new RecordingFactory();
		var options = ScriptedChannel.Opts();
		options.LogWith(factory);
		using var channel = new ScriptedChannel(options, (_, _, _) => throw new InvalidOperationException("boom"));

		await DrainAsync(channel, 2).ConfigureAwait(false);

		factory.Logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().ContainSingle();
	}

	[Test]
	public void TheNullsAreRefused()
	{
		var options = ScriptedChannel.Opts();
		var thrower = () => options.LogWith((ILogger)null!);
		thrower.Should().Throw<ArgumentNullException>();
		var factory = () => options.LogWith((ILoggerFactory)null!);
		factory.Should().Throw<ArgumentNullException>();
		var noOptions = () => ((ScriptedOptions)null!).LogWith(new RecordingLogger());
		noOptions.Should().Throw<ArgumentNullException>();
	}

	[Test]
	public async Task TheCallbacksYouSetBeforeAreStillCalledAfterTheLogLine()
	{
		var logger = new RecordingLogger();
		var order = new List<string>();
		var options = ScriptedChannel.Opts();
		options.ExportRetryCallback = items => order.Add($"user:{items.Count}");
		options.ExportMaxRetriesCallback = items => order.Add($"user-gave-up:{items.Count}");
		options.ExportExceptionCallback = _ => order.Add("user-exception");
		options.ItemsAbandonedCallback = n => order.Add($"user-abandoned:{n}");
		options.ExportItemsAttemptCallback = (_, _) => order.Add("user-attempt");
		options.LogWith(logger);
		using var channel = new ScriptedChannel(options, (_, _, _) => Task.FromResult(new Response { RetryWhole = true }));

		await DrainAsync(channel, 2).ConfigureAwait(false);

		order.Should().Contain("user:2").And.Contain("user-gave-up:2").And.Contain("user-attempt");
		logger.Of(ChannelLoggingExtensions.ExportRetryingEventId).Should().HaveCount(order.Count(o => o == "user:2"));
		logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().HaveCount(order.Count(o => o == "user-gave-up:2"));
	}

	[Test]
	public void TheLogLineIsWrittenBeforeTheCallbackOfTheUserSoAThrowingCallbackDoesNotHideIt()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts();
		options.ItemsAbandonedCallback = _ => throw new InvalidOperationException("the callback of the user");
		options.LogWith(logger);

		var call = () => options.ItemsAbandonedCallback!(3);

		call.Should().Throw<InvalidOperationException>().WithMessage("the callback of the user");
		logger.Of(ChannelLoggingExtensions.ItemsAbandonedEventId).Should().ContainSingle();
	}

	[Test]
	public async Task ALoggerThatThrowsDoesNotBreakTheChannelOrTheCallbacksOfTheUser()
	{
		var logger = new RecordingLogger(throws: true);
		var userSaw = new List<int>();
		var options = ScriptedChannel.Opts(maxRetries: 1);
		options.ExportMaxRetriesCallback = items => userSaw.Add(items.Count);
		options.LogWith(logger);
		using var channel = new ScriptedChannel(options, (_, _, _) => Task.FromResult(new Response { RetryWhole = true }));

		await DrainAsync(channel, 3).ConfigureAwait(false);

		userSaw.Should().Equal(3);
		channel.Calls.Count.Should().Be(2, "one attempt and one retry: the logger did not stop the export loop");
	}

	[Test]
	public async Task TheHooksThatRunForEveryDocumentAreOnlyConnectedWhenTraceIsEnabled()
	{
		var quiet = ScriptedChannel.Opts();
		quiet.LogWith(new RecordingLogger(LogLevel.Debug));
		quiet.PublishToInboundChannelCallback.Should().BeNull();
		quiet.PublishToInboundChannelFailureCallback.Should().BeNull();
		quiet.PublishToOutboundChannelCallback.Should().BeNull();

		var logger = new RecordingLogger(LogLevel.Trace);
		var verbose = ScriptedChannel.Opts();
		verbose.LogWith(logger);
		using var channel = new ScriptedChannel(verbose);
		await DrainAsync(channel, 3).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.PublishToInboundEventId).Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Trace);
		logger.Of(ChannelLoggingExtensions.PublishToOutboundEventId).Should().NotBeEmpty();
	}

	[Test]
	public async Task TheLifecycleOfTheBufferReadersIsLoggedAsDebug()
	{
		var logger = new RecordingLogger();
		var options = ScriptedChannel.Opts();
		options.LogWith(logger);
		using var channel = new ScriptedChannel(options);
		await DrainAsync(channel, 2).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.InboundStartedEventId).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
		logger.Of(ChannelLoggingExtensions.OutboundStartedEventId).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
		var response = logger.Of(ChannelLoggingExtensions.ExportResponseEventId).Should().ContainSingle().Which;
		response.Field<int>("Count").Should().Be(2);
		logger.Of(ChannelLoggingExtensions.ExportDoneEventId).Should().ContainSingle();
	}

	[Test]
	public void EveryEventIdIsUniqueAndItsFieldIsNamedAfterIt()
	{
		var events = typeof(ChannelLoggingExtensions).GetFields().Where(f => f.FieldType == typeof(EventId)).ToList();
		events.Should().NotBeEmpty();
		var ids = events.Select(f => (EventId)f.GetValue(null)!).ToList();
		ids.Select(i => i.Id).Should().OnlyHaveUniqueItems();
		for (var i = 0; i < events.Count; i++)
			events[i].Name.Should().Be(ids[i].Name + "EventId");
	}
}
