// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Threading.Channels;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.Tests;
using Elastic.Transport;
using Elastic.Transport.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>The strict reader of the channel options, and the registration that uses it.</summary>
public class ConfigurationTests
{
	private static IConfiguration Section(params (string Key, string Value)[] values) =>
		new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"Elastic:{v.Key}", v => (string?)v.Value)).Build().GetSection("Elastic");

	[Test]
	public void EveryKeyIsReadIntoTheBufferOptions()
	{
		var options = new BufferOptions();

		var drain = IngestChannelConfiguration.ReadBufferOptions(
			Section(
				("InboundBufferMaxSize", "10"),
				("OutboundBufferMaxSize", "20"),
				("OutboundBufferMaxBytes", "3000"),
				("OutboundBufferMaxLifetime", "00:00:09"),
				("ExportMaxConcurrency", "4"),
				("ExportGuaranteedSlots", "2"),
				("ExportMaxRetries", "7"),
				("BoundedChannelFullMode", "dropoldest"),
				("DrainTimeout", "00:01:00"),
				("DisableLogging", "true")
			),
			options
		);

		_ = options.InboundBufferMaxSize.Should().Be(10);
		_ = options.OutboundBufferMaxSize.Should().Be(20);
		_ = options.OutboundBufferMaxBytes.Should().Be(3000);
		_ = options.OutboundBufferMaxLifetime.Should().Be(TimeSpan.FromSeconds(9));
		_ = options.ExportMaxConcurrency.Should().Be(4);
		_ = options.ExportGuaranteedSlots.Should().Be(2);
		_ = options.ExportMaxRetries.Should().Be(7);
		_ = options.BoundedChannelFullMode.Should().Be(BoundedChannelFullMode.DropOldest);
		_ = drain.Should().Be(TimeSpan.FromMinutes(1));
	}

	[Test]
	public void AnAbsentKeyLeavesTheDefault()
	{
		var options = new BufferOptions();

		var drain = IngestChannelConfiguration.ReadBufferOptions(Section(("ExportMaxRetries", "9")), options);

		_ = options.ExportMaxRetries.Should().Be(9);
		_ = options.InboundBufferMaxSize.Should().Be(new BufferOptions().InboundBufferMaxSize);
		_ = options.OutboundBufferMaxLifetime.Should().Be(new BufferOptions().OutboundBufferMaxLifetime);
		_ = drain.Should().BeNull();
	}

	[Test]
	public void AnUnknownKeyIsAnErrorUnlessTheTransportReadsTheSectionToo()
	{
		var section = Section(("ExportMaxRetries", "9"), ("ExportMaxRetrys", "9"), ("Nodes:0", "http://a:9200"));

		var strict = () => IngestChannelConfiguration.ReadBufferOptions(section, new BufferOptions());
		var shared = () => IngestChannelConfiguration.ReadBufferOptions(section, new BufferOptions(), allowOtherKeys: true);

		_ = strict.Should().Throw<InvalidOperationException>().WithMessage("*ExportMaxRetrys*Nodes*");
		_ = shared.Should().NotThrow("with allowOtherKeys the transport reader polices the keys it knows");
	}

	[Test]
	[Arguments("ExportMaxRetries", "many")]
	[Arguments("InboundBufferMaxSize", "1.5")]
	[Arguments("OutboundBufferMaxLifetime", "soon")]
	[Arguments("DrainTimeout", "later")]
	[Arguments("DisableLogging", "maybe")]
	[Arguments("BoundedChannelFullMode", "Sideways")]
	[Arguments("BoundedChannelFullMode", "42")]
	public void AValueThatDoesNotParseNamesTheKey(string key, string value)
	{
		var read = () => IngestChannelConfiguration.ReadBufferOptions(Section((key, value)), new BufferOptions());

		_ = read.Should().Throw<InvalidOperationException>().WithMessage($"*'{value}' for {key}*");
	}

	[Test]
	public void TheKeysTheTransportShouldAcceptAreTheKeysThisReaderKnows()
	{
		var keys = IngestChannelConfiguration.Keys;

		_ = keys.Should().Contain(["InboundBufferMaxSize", "ExportMaxRetries", "BoundedChannelFullMode", "DrainTimeout", "DisableLogging", "Spool"]);
		_ = keys.Should().OnlyHaveUniqueItems();
	}

	[Test]
	public void ASpoolSectionIsLeftToTheSpoolReader()
	{
		var options = new BufferOptions();

		var read = () => IngestChannelConfiguration.ReadBufferOptions(Section(("ExportMaxRetries", "5"), ("Spool:Directory", "/var/spool"), ("Spool:MaxBytes", "100")), options);

		_ = read.Should().NotThrow();
		_ = options.ExportMaxRetries.Should().Be(5);
	}

	[Test]
	public void ARegisteredChannelTakesItsOptionsFromTheSection()
	{
		IngestChannelOptions<TestDocument>? seen = null;
		var services = new ServiceCollection();
		_ = services.AddSingleton<ITransport>(Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse(BulkResponseBuilder.CreateResponse(201)))));
		_ = services.AddIngestChannel<TestDocument>(
			Cluster.IndexContext<TestDocument>(),
			Section(("ExportMaxRetries", "5"), ("OutboundBufferMaxSize", "50"), ("DrainTimeout", "00:00:00"), ("DisableLogging", "true")),
			(_, o) => seen = o
		);
		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<IngestChannel<TestDocument>>();

		_ = seen.Should().NotBeNull();
		_ = seen!.BufferOptions.ExportMaxRetries.Should().Be(5);
		_ = seen.BufferOptions.OutboundBufferMaxSize.Should().Be(50);
	}

	[Test]
	public void ConfigureRunsAfterTheSectionAndTheRegistrationFailsAtStartUpForABadSection()
	{
		IngestChannelOptions<TestDocument>? seen = null;
		var services = new ServiceCollection();
		_ = services.AddSingleton<ITransport>(Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse(BulkResponseBuilder.CreateResponse(201)))));
		_ = services.AddIngestChannel<TestDocument>(
			Cluster.IndexContext<TestDocument>(),
			Section(("ExportMaxRetries", "5")),
			(_, o) =>
			{
				seen = o;
				o.BufferOptions.ExportMaxRetries = 1;
			},
			drainTimeout: TimeSpan.Zero
		);
		using var provider = services.BuildServiceProvider();
		_ = provider.GetRequiredService<IngestChannel<TestDocument>>();
		_ = seen!.BufferOptions.ExportMaxRetries.Should().Be(1);

		var bad = () => new ServiceCollection().AddIngestChannel<TestDocument>(Cluster.IndexContext<TestDocument>(), Section(("ExportMaxRetrys", "5")));
		_ = bad.Should().Throw<InvalidOperationException>().WithMessage("*ExportMaxRetrys*");
	}

	[Test]
	public void OneSectionCanHoldTheTransportSettingsAndTheChannelOptions()
	{
		var section = Section(("Uri", "http://a:9200"), ("RequestTimeout", "00:00:07"), ("ExportMaxRetries", "5"), ("DrainTimeout", "00:00:00"));

		var descriptor = section.ToTransportConfiguration(IngestChannelConfiguration.Keys);
		var options = new BufferOptions();
		var drain = IngestChannelConfiguration.ReadBufferOptions(section, options, allowOtherKeys: true);

		_ = ((ITransportConfiguration)descriptor).RequestTimeout.Should().Be(TimeSpan.FromSeconds(7));
		_ = options.ExportMaxRetries.Should().Be(5);
		_ = drain.Should().Be(TimeSpan.Zero);

		// a key that neither reader knows is rejected by the transport's reader
		var misspelled = Section(("Uri", "http://a:9200"), ("ExportMaxRetrys", "5"));
		var read = () => misspelled.ToTransportConfiguration(IngestChannelConfiguration.Keys);
		_ = read.Should().Throw<InvalidOperationException>().WithMessage("*ExportMaxRetrys*");
		// and without the keys of the channel, the transport rejects the channel's
		var strictTransport = () => section.ToTransportConfiguration();
		_ = strictTransport.Should().Throw<InvalidOperationException>().WithMessage("*ExportMaxRetries*");
	}
}
