// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>A segment records where its records are sent, and a lease gives it back.</summary>
public class DiskSpoolTargetTests
{
	private static RecordBatch Batch(string? target, params string[] records)
	{
		var batch = SpoolHarness.Batch(records);
		batch.Target = target;
		return batch;
	}

	private static async Task<(string? Target, string[] Records)[]> LeaseAllAsync(DiskSpool spool)
	{
		var all = new System.Collections.Generic.List<(string?, string[])>();
		using var cts = new CancellationTokenSource(200);
		try
		{
			while (await spool.LeaseAsync(cts.Token) is { } lease)
			{
				all.Add((lease.Batch.Target, SpoolHarness.Records(lease.Batch)));
				spool.Complete(lease, SpoolHarness.All(lease.Batch.Count, RecordResult.Done), false);
				lease.Batch.Dispose();
			}
		}
		catch (System.OperationCanceledException)
		{
			// nothing more is waiting
		}
		return all.ToArray();
	}

	[Test]
	public async Task ATargetSurvivesARestart()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
			await first.AppendAsync(Batch("logs-old/_bulk?pipeline=p", "a", "b"), CancellationToken.None);

		using var second = await h.StartAsync();

		var leased = await LeaseAllAsync(second);
		leased.Should().HaveCount(1);
		leased[0].Target.Should().Be("logs-old/_bulk?pipeline=p");
		leased[0].Records.Should().Equal("a", "b");
	}

	[Test]
	public async Task BatchesForDifferentTargetsAreInSegmentsOfTheirOwnAndKeepTheirOrder()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(Batch("one/_bulk", "1"), CancellationToken.None);
		await spool.AppendAsync(Batch("one/_bulk", "2"), CancellationToken.None);
		await spool.AppendAsync(Batch("two/_bulk", "3"), CancellationToken.None);
		await spool.AppendAsync(Batch("one/_bulk", "4"), CancellationToken.None);

		h.SegmentFiles().Should().HaveCount(3);
		var leased = await LeaseAllAsync(spool);
		leased.Select(l => (l.Target, string.Join(",", l.Records))).Should().Equal(("one/_bulk", "1"), ("one/_bulk", "2"), ("two/_bulk", "3"), ("one/_bulk", "4"));
	}

	[Test]
	public async Task ABatchWithoutATargetComesBackWithoutOne()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
			await first.AppendAsync(Batch(null, "x"), CancellationToken.None);
		using var second = await h.StartAsync();

		(await LeaseAllAsync(second)).Should().ContainSingle().Which.Target.Should().BeNull();
	}

	[Test]
	public async Task ATargetThatDoesNotFitTheHeaderIsNotDurable()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();

		var outcome = await spool.AppendAsync(Batch(new string('t', SpoolFormat.MaxTargetBytes + 1), "x"), CancellationToken.None);

		outcome.Should().Be(SpoolAppend.NotDurable);
		spool.Statistics.WriteFailures.Should().Be(1);
	}

	[Test]
	public async Task ADamagedTargetQuarantinesTheSegment()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
			await first.AppendAsync(Batch("logs/_bulk", "x"), CancellationToken.None);
		var file = h.SegmentFiles().Single();
		var bytes = h.Fs.File.ReadAllBytes(file);
		bytes[SpoolFormat.HeaderSize + 2] ^= 0xFF;
		h.Fs.File.WriteAllBytes(file, bytes);

		using var second = await h.StartAsync();

		second.Statistics.QuarantinedSegments.Should().Be(1);
		(await LeaseAllAsync(second)).Should().BeEmpty();
	}
}
