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
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Bulk;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>Progress, the rejected stream and the cap on recorded failures of <c>IngestAllAsync</c> (docs/architecture/exporter.md).</summary>
public class IngestAllProgressProperties
{
	[Test]
	public async Task ProgressRejectionsAndTheCapHoldForRandomRuns()
	{
		var gen = Gen.Select(Gen.Int[0, 150], Gen.Int[1, 20], Gen.Int[1, 4], Gen.Int[0, 12])
			.SelectMany(x => Gen.Bool.Array[x.Item1].Select(fail => (n: x.Item1, batch: x.Item2, concurrency: x.Item3, cap: x.Item4, fail)));

		await gen.SampleAsync(async x =>
		{
			var docs = Enumerable.Range(0, x.n).Select(i => new Doc($"id{i}", "n", i)).ToArray();
			var t = new ScriptedTransport((_, r) => ScriptedResponse.Items(ScriptedTransport.IdsOf(r)
				.Select(id => x.fail[int.Parse(id[2..], System.Globalization.CultureInfo.InvariantCulture)] ? 400 : 201).ToArray()));
			var progress = new List<IngestProgress>();
			var rejected = new List<long>();
			var rejectedCalls = 0;
			var inside = 0;
			var overlapped = false;

			void Enter()
			{
				if (Interlocked.Increment(ref inside) > 1)
					overlapped = true;
			}

			var options = new IngestAllOptions
			{
				BatchSize = x.batch,
				MaxConcurrency = x.concurrency,
				MaxRecordedFailures = x.cap,
				Retry = BulkRetryPolicy.Default with { Backoff = static _ => TimeSpan.Zero },
				OnProgress = p =>
				{
					Enter();
					progress.Add(p);
					Thread.Sleep(0);
					Interlocked.Decrement(ref inside);
				},
				OnRejected = batch =>
				{
					Enter();
					rejectedCalls++;
					batch.Should().NotBeEmpty();
					rejected.AddRange(batch.Select(f => f.Position));
					Thread.Sleep(0);
					Interlocked.Decrement(ref inside);
				}
			};

			var result = await BulkSender.IngestAllAsync(t.Transport, BulkTestContext.Default.Doc, docs, "p", static d => BulkAction.Index(d.Id), options);

			var failing = Enumerable.Range(0, x.n).Where(i => x.fail[i]).Select(i => (long)i).ToArray();
			overlapped.Should().BeFalse("callbacks are called one at a time");
			progress.Should().HaveCount((int)result.Batches);
			for (var i = 1; i < progress.Count; i++)
			{
				progress[i].BatchesSettled.Should().Be(progress[i - 1].BatchesSettled + 1);
				progress[i].ItemsSettled.Should().BeGreaterThan(progress[i - 1].ItemsSettled);
				progress[i].Failed.Should().BeGreaterThanOrEqualTo(progress[i - 1].Failed);
				progress[i].Read.Should().BeGreaterThanOrEqualTo(progress[i - 1].Read);
			}
			if (progress.Count > 0)
			{
				var last = progress[^1];
				last.Read.Should().Be(result.Read);
				last.Batches.Should().Be(result.Batches);
				last.BatchesSettled.Should().Be(result.Batches);
				last.ItemsSettled.Should().Be(result.Read);
				last.Failed.Should().Be(result.Failed);
				last.Succeeded.Should().Be(result.Succeeded);
			}

			rejected.OrderBy(p => p).Should().Equal(failing, "every rejected item is reported once");
			result.Failed.Should().Be(failing.Length);
			result.Failures.Should().HaveCount(Math.Min(failing.Length, x.cap));
			result.FailuresTruncated.Should().Be(failing.Length > x.cap);
			result.Failures.Select(f => f.Position).Should().BeInAscendingOrder().And.OnlyContain(p => failing.Contains(p));
			result.Succeeded.Should().Be(x.n - failing.Length);
		}, iter: 150);
	}
}
