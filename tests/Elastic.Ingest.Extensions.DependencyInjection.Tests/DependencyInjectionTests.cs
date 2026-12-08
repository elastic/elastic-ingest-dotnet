// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.Tests;
using Elastic.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>Registering channels with the container: the transport it writes through, the logger, the keys and the drain at disposal.</summary>
public class DependencyInjectionTests
{
	private static ITransport BulkTransport(params int[] statuses) =>
		Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse(BulkResponseBuilder.CreateResponse(statuses))));

	private static ServiceCollection Services(ITransport? transport = null, RecordingFactory? factory = null)
	{
		var services = new ServiceCollection();
		if (transport != null)
			_ = services.AddSingleton(transport);
		if (factory != null)
			_ = services.AddSingleton<ILoggerFactory>(factory);
		return services;
	}

	[Test]
	public void TheChannelWritesThroughTheTransportOfTheContainer()
	{
		var transport = BulkTransport(201);
		IngestChannelOptions<TestDocument>? seen = null;
		var services = Services(transport);
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), (_, o) => seen = o, drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();

		var channel = provider.GetRequiredService<IngestChannel<TestDocument>>();

		channel.Should().NotBeNull();
		seen.Should().NotBeNull();
		seen!.Transport.Should().BeSameAs(transport);
		provider.GetRequiredService<IngestChannel<TestDocument>>().Should().BeSameAs(channel, "a channel is a singleton");
	}

	[Test]
	public void ARegisteredChannelBootstrapsLikeAnyOtherAndConfigureCanTurnItOff()
	{
		IngestChannelOptions<TestDocument>? byDefault = null;
		IngestChannelOptions<TestDocument>? managed = null;
		var services = Services(BulkTransport(201));
		_ = services.AddKeyedSingleton("managed", BulkTransport(201));
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), (_, o) => byDefault = o, drainTimeout: TimeSpan.Zero);
		_ = services.AddKeyedIngestChannel<TestDocument>("managed", Cluster.IndexContext<TestDocument>(),
			(_, o) => { o.BootstrapMethod = BootstrapMethod.None; managed = o; }, drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();
		_ = provider.GetRequiredService<IngestChannel<TestDocument>>();
		_ = provider.GetRequiredKeyedService<IngestChannel<TestDocument>>("managed");

		byDefault!.BootstrapMethod.Should().Be(BootstrapMethod.Failure, "registration adds nothing to the default of a channel");
		managed!.BootstrapMethod.Should().Be(BootstrapMethod.None);
	}

	[Test]
	public async Task TheChannelLogsToTheLoggerFactoryOfTheContainerUnlessItIsDisabled()
	{
		var factory = new RecordingFactory();
		var services = Services(BulkTransport(400), factory);
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<IngestChannel<TestDocument>>();

		channel.TryWrite(new TestDocument()).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();

		factory.LastCategory.Should().Be("Elastic.Ingest.TestDocument");
		factory.Logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle()
			.Which.Field<string>("FirstRejection").Should().StartWith("400 invalid_index_name_exception");

		var quiet = new RecordingFactory();
		var quietServices = Services(BulkTransport(400), quiet);
		_ = quietServices.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), drainTimeout: TimeSpan.Zero, disableLogging: true);
		using var quietProvider = quietServices.BuildServiceProvider();
		var quietChannel = quietProvider.GetRequiredService<IngestChannel<TestDocument>>();
		quietChannel.TryWrite(new TestDocument()).Should().BeTrue();
		(await quietChannel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();
		quiet.LastCategory.Should().BeNull("logging was disabled: no logger was even asked for");
		quiet.Logger.Entries.Should().BeEmpty();
	}

	[Test]
	public void AContainerWithoutALoggerFactoryStillBuildsTheChannel()
	{
		var services = Services(BulkTransport(201));
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IngestChannel<TestDocument>>().Should().NotBeNull();
	}

	[Test]
	public async Task TheCallbacksSetInConfigureStillRunWhenTheLoggingIsAdded()
	{
		var factory = new RecordingFactory();
		var gaveUp = new List<int>();
		var services = Services(BulkTransport(), factory);
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(),
			(_, o) => o.ExportMaxRetriesCallback = items => gaveUp.Add(items.Count), drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<IngestChannel<TestDocument>>();
		// a response without items, for a batch of one: nothing to match, nothing retried. A failed export gives up.
		var failing = Services(Cluster.CreateClient(v => v.ClientCalls(c => c.FailAlways(500))), factory);
		_ = failing.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(),
			(_, o) => o.ExportMaxRetriesCallback = items => gaveUp.Add(items.Count), drainTimeout: TimeSpan.Zero);
		using var failingProvider = failing.BuildServiceProvider();
		var failingChannel = failingProvider.GetRequiredService<IngestChannel<TestDocument>>();
		failingChannel.TryWrite(new TestDocument()).Should().BeTrue();
		(await failingChannel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();

		gaveUp.Should().Equal(1);
		factory.Logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Should().ContainSingle().Which.Field<int>("Count").Should().Be(1);
		channel.Should().NotBeNull();
	}

	[Test]
	public void KeyedChannelsUseTheTransportOfTheSameKey()
	{
		var one = BulkTransport(201);
		var two = BulkTransport(201);
		var seen = new Dictionary<string, ITransport>();
		var services = new ServiceCollection();
		_ = services.AddKeyedSingleton("one", one);
		_ = services.AddKeyedSingleton("two", two);
		_ = services.AddKeyedIngestChannel<TestDocument>("one", Cluster.IndexContext<TestDocument>(), (_, o) => seen["one"] = o.Transport, drainTimeout: TimeSpan.Zero);
		_ = services.AddKeyedIngestChannel<TestDocument>("two", Cluster.IndexContext<TestDocument>(), (_, o) => seen["two"] = o.Transport, drainTimeout: TimeSpan.Zero);
		using var provider = services.BuildServiceProvider();

		var channelOne = provider.GetRequiredKeyedService<IngestChannel<TestDocument>>("one");
		var channelTwo = provider.GetRequiredKeyedService<IngestChannel<TestDocument>>("two");

		channelOne.Should().NotBeSameAs(channelTwo);
		seen["one"].Should().BeSameAs(one);
		seen["two"].Should().BeSameAs(two);
	}

	[Test]
	public void ARegistrationWithoutATransportFailsWhenTheChannelIsResolved()
	{
		var services = new ServiceCollection();
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>());
		using var provider = services.BuildServiceProvider();

		var resolve = () => provider.GetRequiredService<IngestChannel<TestDocument>>();

		resolve.Should().Throw<InvalidOperationException>().WithMessage("*ITransport*");
	}

	private static ITransport SlowBulkTransport(TimeSpan takes, params int[] statuses) =>
		Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse(BulkResponseBuilder.CreateResponse(statuses)).Takes(takes)));

	private static void BatchThatOnlyADrainSends(IngestChannelOptions<TestDocument> options)
	{
		// not full, and it waits an hour: only a drain or a dispose sends it
		options.BufferOptions.OutboundBufferMaxSize = 100;
		options.BufferOptions.OutboundBufferMaxLifetime = TimeSpan.FromHours(1);
		options.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1);
	}

	[Test]
	public async Task DisposingTheContainerDrainsTheChannelFirst()
	{
		var abandoned = new List<long>();
		var responses = 0;
		var services = Services(SlowBulkTransport(TimeSpan.FromMilliseconds(500), 201, 201, 201));
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), (_, o) =>
		{
			BatchThatOnlyADrainSends(o);
			o.ItemsAbandonedCallback = abandoned.Add;
			o.ExportResponseCallback = (_, _) => Interlocked.Increment(ref responses);
		}, drainTimeout: TimeSpan.FromSeconds(30));
		var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<IngestChannel<TestDocument>>();
		for (var i = 0; i < 3; i++)
			channel.TryWrite(new TestDocument()).Should().BeTrue();

		await Task.Run(provider.Dispose).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);

		responses.Should().Be(1, "the batch was exported before the channel was disposed");
		abandoned.Should().BeEmpty("the drain waited for what the channel accepted");
	}

	[Test]
	public async Task WithoutADrainTimeoutDisposingTheContainerLosesWhatWasNotExported()
	{
		var abandoned = new List<long>();
		var services = Services(SlowBulkTransport(TimeSpan.FromSeconds(10), 201, 201, 201));
		_ = services.AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), (_, o) =>
		{
			BatchThatOnlyADrainSends(o);
			o.ItemsAbandonedCallback = abandoned.Add;
		}, drainTimeout: TimeSpan.Zero);
		var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<IngestChannel<TestDocument>>();
		for (var i = 0; i < 3; i++)
			channel.TryWrite(new TestDocument()).Should().BeTrue();

		await Task.Run(provider.Dispose).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);

		abandoned.Should().Equal([3L], "nothing waited for the slow export, and the callback says how many documents were lost");
	}

	[Test]
	public void TheEventIdsAndTheCategoryDoNotMeetThoseOfTheTransport()
	{
		// Elastic.Transport's LogWith uses the ids 1 to 3 and the category "Elastic.Transport"
		var ids = typeof(ChannelLoggingExtensions).GetFields().Where(f => f.FieldType == typeof(EventId)).Select(f => (EventId)f.GetValue(null)!).ToList();
		ids.Should().NotBeEmpty();
		ids.Should().OnlyContain(i => i.Id >= 1000);
		ids.Select(i => i.Id).Should().OnlyHaveUniqueItems();
		ids.Select(i => i.Name).Should().OnlyHaveUniqueItems().And.NotContain(["RequestCompleted", "NodeMarkedDead", "NodeRecovered"]);
		ChannelLoggingExtensions.LoggerCategory.Should().NotBe("Elastic.Transport");
	}
}
