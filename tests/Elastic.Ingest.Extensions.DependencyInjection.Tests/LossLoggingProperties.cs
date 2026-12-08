// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Tests;
using CsCheck;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>
/// The promise of the logger: a document that is lost is in the log, as an error that carries how many, and nothing else is an error.
/// The model is written from what the options document, not from the code: a document the server rejects, one that is retried until the
/// budget is gone, and one that is still in flight when the channel is disposed are the three ways to lose a document.
/// </summary>
[NotInParallel]
public class LossLoggingProperties
{
	private static readonly int[] Statuses = [201, 400, 429];

	/// <summary>Per document: stored (201), rejected (400) or asked to be retried for ever (429).</summary>
	[Test]
	public async Task EveryDocumentTheServerRejectsOrTheChannelGivesUpOnIsInTheLogAsAnErrorWithItsCount()
	{
		var scenarios = Gen.Select(Gen.Int[0, 40], Gen.Int[1, 12], Gen.Int[0, 3], Gen.Int[0, 2].Select(i => Statuses[i]).Array[40]);
		await scenarios.SampleAsync(async x =>
		{
			var (n, outbound, maxRetries, status) = x;
			var logger = new RecordingLogger();
			var options = BulkChannel.Opts(o =>
			{
				o.BufferOptions.OutboundBufferMaxSize = outbound;
				o.BufferOptions.ExportMaxRetries = maxRetries;
			});
			options.LogWith(logger, item => $"status {item.Status}");
			using var channel = new BulkChannel(options, id => status[id]);

			for (var i = 0; i < n; i++)
				(await channel.WaitToWriteAsync(new Doc(i)).ConfigureAwait(false)).Should().BeTrue();
			var drained = await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false);
			drained.Should().BeTrue();

			var ids = Enumerable.Range(0, n).ToList();
			var rejected = ids.Count(id => status[id] == 400);
			var givenUp = ids.Count(id => status[id] == 429);

			logger.Of(ChannelLoggingExtensions.ItemsRejectedEventId).Sum(e => e.Field<int>("Count")).Should().Be(rejected);
			logger.Of(ChannelLoggingExtensions.ExportGaveUpEventId).Sum(e => e.Field<int>("Count")).Should().Be(givenUp);
			logger.Errors.Should().OnlyContain(e => e.EventId.Id == ChannelLoggingExtensions.ItemsRejectedEventId.Id || e.EventId.Id == ChannelLoggingExtensions.ExportGaveUpEventId.Id);
			logger.Errors.Should().OnlyContain(e => e.Field<int>("Count") > 0, "an error that counts nothing is noise");
			logger.Of(ChannelLoggingExtensions.ItemsAbandonedEventId).Should().BeEmpty("the channel was drained");
		}, iter: 40).ConfigureAwait(false);
	}

	/// <summary>
	/// How many documents a dispose loses depends on how far the export got, which is the channel's accounting and tested with it. What
	/// the logger promises is that its error says the same as the callback: one entry for each call, with the number it was called with.
	/// </summary>
	[Test]
	public async Task TheErrorForADisposedChannelSaysWhatTheCallbackSaid()
	{
		await Gen.Int[1, 30].SampleAsync(async n =>
		{
			var logger = new RecordingLogger();
			var callbackSaw = new System.Collections.Concurrent.ConcurrentQueue<long>();
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = ScriptedChannel.Opts(inbound: 100, outbound: 5, lifetime: TimeSpan.FromHours(1));
			options.ItemsAbandonedCallback = callbackSaw.Enqueue;
			options.LogWith(logger);
			var channel = new ScriptedChannel(options, async (_, _, ct) =>
			{
				await release.Task.WaitAsync(ct).ConfigureAwait(false);
				return new Response();
			});
			for (var i = 0; i < n; i++)
				channel.TryWrite(new Item(i)).Should().BeTrue();

			await Task.Run(channel.Dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
			release.TrySetResult(true);

			logger.Of(ChannelLoggingExtensions.ItemsAbandonedEventId).Select(e => e.Field<long>("Count")).Should().Equal(callbackSaw);
			// the cancelled export is an exception too, and the documents it held are given up on
			logger.Errors.Should().OnlyContain(e => e.EventId.Id == ChannelLoggingExtensions.ItemsAbandonedEventId.Id || e.EventId.Id == ChannelLoggingExtensions.ExportGaveUpEventId.Id || e.EventId.Id == ChannelLoggingExtensions.ExportFailedEventId.Id);
		}, iter: 20).ConfigureAwait(false);
	}
}
