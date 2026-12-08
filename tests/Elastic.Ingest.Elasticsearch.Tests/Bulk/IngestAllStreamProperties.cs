// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Bulk;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>The stream form of the sender's <c>IngestAllAsync</c> (docs/architecture/exporter.md, "Streaming updates").</summary>
public class IngestAllStreamProperties
{
	private static BulkSender<Doc, Doc> Sender(ScriptedTransport t) => BulkSender.Create(
		t.Transport, BulkTestContext.Default.Doc, static d => BulkAction.Index(d.Id), "p", BulkRetryPolicy.Default with { Backoff = static _ => TimeSpan.Zero });

	[Test]
	public async Task TheStreamEndsWhereTheResultEndsAndEveryFailureComesOnce()
	{
		var gen = Gen.Select(Gen.Int[0, 150], Gen.Int[1, 20], Gen.Int[1, 4], Gen.Bool)
			.SelectMany(x => Gen.Bool.Array[x.Item1].Select(fail => (n: x.Item1, batch: x.Item2, concurrency: x.Item3, async: x.Item4, fail)));

		await gen.SampleAsync(async x =>
		{
			var docs = Enumerable.Range(0, x.n).Select(i => new Doc($"id{i}", "n", i)).ToArray();
			ScriptedTransport NewTransport() => new((_, r) => ScriptedResponse.Items(ScriptedTransport.IdsOf(r)
				.Select(id => x.fail[int.Parse(id[2..], System.Globalization.CultureInfo.InvariantCulture)] ? 400 : 201).ToArray()));
			var options = new IngestAllOptions { BatchSize = x.batch, MaxConcurrency = x.concurrency, MaxRecordedFailures = int.MaxValue };

			var result = await Sender(NewTransport()).IngestAllAsync(docs, options);

			var updates = new List<BulkIngestUpdate>();
			var stream = x.async
				? Sender(NewTransport()).IngestAllProgressAsync(Async(docs), options)
				: Sender(NewTransport()).IngestAllProgressAsync(docs, options);
			await foreach (var u in stream)
				updates.Add(u);

			// the last update is the end state, the ones before it one per settled batch
			updates.Should().HaveCount((int)result.Batches + 1);
			var last = updates[^1];
			last.Progress.Read.Should().Be(result.Read);
			last.Progress.Batches.Should().Be(result.Batches);
			last.Progress.BatchesSettled.Should().Be(result.Batches);
			last.Progress.ItemsSettled.Should().Be(result.Read);
			last.Progress.Failed.Should().Be(result.Failed);
			last.Failures.Should().BeEmpty("each failure came with its batch");

			for (var i = 1; i < updates.Count - 1; i++)
				updates[i].Progress.BatchesSettled.Should().Be(updates[i - 1].Progress.BatchesSettled + 1);

			// every failure of the result came exactly once, with the batch that left it
			var streamed = updates.SelectMany(u => u.Failures).Select(f => f.Position).OrderBy(p => p).ToArray();
			streamed.Should().Equal(result.Failures.Select(f => f.Position).OrderBy(p => p));
		}, iter: 100);
	}

	[Test]
	public async Task StoppingEarlyCancelsTheRunAndNothingOutlivesTheEnumeration()
	{
		var started = 0;
		var t = new ScriptedTransport((_, r) =>
		{
			Interlocked.Increment(ref started);
			return ScriptedResponse.Items(ScriptedTransport.IdsOf(r).Select(_ => 201).ToArray());
		});
		var docs = Enumerable.Range(0, 1_000_000).Select(i => new Doc($"id{i}", "n", i));

		await foreach (var _ in Sender(t).IngestAllProgressAsync(docs, new IngestAllOptions { BatchSize = 10, MaxConcurrency = 2 }))
			break;

		// the enumeration only returns once the run is over: the count does not move any more
		var after = Volatile.Read(ref started);
		await Task.Delay(100);
		Volatile.Read(ref started).Should().Be(after);
		after.Should().BeLessThan(100_000, "the run was cancelled, not run to the end of a million documents");
	}

	[Test]
	public async Task AFaultIsThrownAfterTheUpdatesBeforeIt()
	{
		static IEnumerable<Doc> Faulting()
		{
			for (var i = 0; i < 25; i++)
				yield return new Doc($"id{i}", "n", i);
			throw new InvalidOperationException("source broke");
		}

		var act = async () =>
		{
			await foreach (var _ in Sender(ScriptedTransport.AlwaysSucceeds()).IngestAllProgressAsync(Faulting(), new IngestAllOptions { BatchSize = 10, MaxConcurrency = 1 }))
			{ }
		};

		await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("source broke");
	}

	private static async IAsyncEnumerable<Doc> Async(IEnumerable<Doc> docs)
	{
		foreach (var d in docs)
		{
			yield return d;
			await Task.Yield();
		}
	}
}
