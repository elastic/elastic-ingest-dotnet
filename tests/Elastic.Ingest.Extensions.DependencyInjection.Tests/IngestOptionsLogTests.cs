// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch;
using Elastic.Ingest.Elasticsearch.Tests;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>The options of the Elasticsearch channels describe a rejected document by its status and reason without being told how.</summary>
public class IngestOptionsLogTests
{
	private static async Task<RecordingLogger> RejectOneAsync(Action<IngestChannelOptions<TestDocument>, RecordingLogger, RecordingFactory> connect)
	{
		var logger = new RecordingLogger();
		var factory = new RecordingFactory();
		var transport = Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse(BulkResponseBuilder.CreateResponse(400))));
		var options = new IngestChannelOptions<TestDocument>(transport, Cluster.IndexContext<TestDocument>());
		connect(options, logger, factory);
		using var channel = new IngestChannel<TestDocument>(options);
		channel.TryWrite(new TestDocument()).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();
		return factory.LastCategory != null ? factory.Logger : logger;
	}

	[Test]
	public async Task ALoggerGetsTheStatusAndTheReasonOfTheFirstRejection()
	{
		var logger = await RejectOneAsync((o, l, _) => o.LogWith(l)).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle()
			.Which.Field<string>("FirstRejection").Should().Be("400 invalid_index_name_exception: invalid index name");
	}

	[Test]
	public async Task ALoggerFactoryGetsTheStatusAndTheReasonOfTheFirstRejection()
	{
		var logger = await RejectOneAsync((o, _, f) => o.LogWith(f)).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle()
			.Which.Field<string>("FirstRejection").Should().Be("400 invalid_index_name_exception: invalid index name");
	}

	[Test]
	public async Task YourOwnDescriptionReplacesTheDefault()
	{
		var logger = await RejectOneAsync((o, l, _) => ((Elastic.Channels.ResponseItemsChannelOptionsBase<TestDocument, Elastic.Ingest.Elasticsearch.Serialization.BulkResponse, Elastic.Ingest.Elasticsearch.Serialization.BulkResponseItem>)o)
			.LogWith(l, item => $"mine {item.Status}")).ConfigureAwait(false);

		logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Should().ContainSingle()
			.Which.Field<string>("FirstRejection").Should().Be("mine 400");
	}
}
