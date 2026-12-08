// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Diagnostics;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The stream form of a channel's <c>IngestAllAsync</c> (docs/architecture/exporter.md, "Streaming updates").</summary>
public class IngestAllStreamProperties
{
	private static IEnumerable<NoopBufferedChannel.NoopEvent> Events(int n) =>
		Enumerable.Range(0, n).Select(i => new NoopBufferedChannel.NoopEvent { Id = i });

	private static async IAsyncEnumerable<NoopBufferedChannel.NoopEvent> AsyncEvents(int n)
	{
		foreach (var e in Events(n))
		{
			yield return e;
			await Task.Yield();
		}
	}

	[Test]
	public async Task TheStreamEndsWhereTheResultEnds()
	{
		await Gen.Select(Gen.Int[0, 200], Gen.Int[1, 25], Gen.Int[1, 4], Gen.Bool).SampleAsync(async x =>
		{
			var (n, batch, concurrency, async) = x;
			using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = batch, ExportMaxConcurrency = concurrency });

			var result = await channel.IngestAllAsync(Events(n), concurrency);

			var updates = new List<IngestProgress>();
			var stream = async ? channel.IngestAllProgressAsync(AsyncEvents(n), concurrency) : channel.IngestAllProgressAsync(Events(n), concurrency);
			await foreach (var u in stream)
				updates.Add(u);

			updates.Should().HaveCount((int)result.Batches + 1, "one update per settled batch, then the end state");
			var last = updates[^1];
			last.Read.Should().Be(result.Read);
			last.Batches.Should().Be(result.Batches);
			last.BatchesSettled.Should().Be(result.Batches);
			last.ItemsSettled.Should().Be(result.Read);
			last.Failed.Should().Be(result.RetriesExhausted);
			for (var i = 1; i < updates.Count - 1; i++)
				updates[i].BatchesSettled.Should().Be(updates[i - 1].BatchesSettled + 1);
			channel.InflightExportOperations.Should().Be(0);
		}, iter: 100);
	}

	[Test]
	public async Task StoppingEarlyCancelsTheRun()
	{
		using var channel = new NoopBufferedChannel(new BufferOptions { OutboundBufferMaxSize = 10, ExportMaxConcurrency = 2 });
		await foreach (var _ in channel.IngestAllProgressAsync(Events(10_000_000), 2))
			break;

		// the enumeration returned, so the run is over: nothing is exporting
		channel.InflightExportOperations.Should().Be(0);
	}
}
