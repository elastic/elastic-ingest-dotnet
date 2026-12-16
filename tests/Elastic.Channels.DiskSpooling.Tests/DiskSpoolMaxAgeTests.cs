// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>A batch that waited longer than <see cref="DiskSpoolOptions.MaxAge"/> is not sent.</summary>
public class DiskSpoolMaxAgeTests
{
	private static readonly TimeSpan Age = TimeSpan.FromMinutes(10);

	private static Task<DiskSpool> StartAsync(SpoolHarness h, DeadLetterReason on = DeadLetterReason.Rejected | DeadLetterReason.Exhausted) =>
		h.StartAsync(o =>
		{
			o.MaxAge = Age;
			o.DeadLetterOn = on;
		});

	[Test]
	public async Task ABatchWithinItsAgeIsSentAndAnOlderOneIsNot()
	{
		var h = new SpoolHarness();
		using var spool = await StartAsync(h);
		await spool.AppendAsync(SpoolHarness.Batch("old"), CancellationToken.None);
		h.Time.Advance(Age - TimeSpan.FromSeconds(1));
		await spool.AppendAsync(SpoolHarness.Batch("young"), CancellationToken.None);
		h.Time.Advance(TimeSpan.FromSeconds(2));

		(await SpoolHarness.DrainAsync(spool)).Should().Equal("young");
		spool.Statistics.ExpiredRecords.Should().Be(1);
		spool.Statistics.PendingRecords.Should().Be(0);
	}

	[Test]
	public async Task AgeIsMeasuredFromTheAppendAndSurvivesARestart()
	{
		var h = new SpoolHarness();
		using (var first = await StartAsync(h))
			await first.AppendAsync(SpoolHarness.Batch("kept for a while"), CancellationToken.None);
		h.Time.Advance(Age + TimeSpan.FromSeconds(1));

		using var second = await StartAsync(h);

		(await SpoolHarness.DrainAsync(second)).Should().BeEmpty();
		second.Statistics.ExpiredRecords.Should().Be(1);
	}

	[Test]
	public async Task ABatchThatIsStillYoungIsSentAfterARestart()
	{
		var h = new SpoolHarness();
		using (var first = await StartAsync(h))
			await first.AppendAsync(SpoolHarness.Batch("young"), CancellationToken.None);
		h.Time.Advance(Age / 2);

		using var second = await StartAsync(h);

		(await SpoolHarness.DrainAsync(second)).Should().Equal("young");
		second.Statistics.ExpiredRecords.Should().Be(0);
	}

	[Test]
	public async Task ExpiredRecordsGoToTheDeadLetterQueueOnlyWhenAskedFor()
	{
		var h = new SpoolHarness();
		using var spool = await StartAsync(h, DeadLetterReason.Expired);
		await spool.AppendAsync(SpoolHarness.Batch("a", "b"), CancellationToken.None);
		h.Time.Advance(Age + TimeSpan.FromSeconds(1));

		(await SpoolHarness.DrainAsync(spool)).Should().BeEmpty();

		var letters = await spool.DeadLetters!.ReadAsync(10, CancellationToken.None);
		letters.Select(l => l.Reason).Should().AllBeEquivalentTo(DeadLetterReason.Expired);
		letters.Select(l => Encoding.UTF8.GetString(l.Record.Span)).Should().Equal("a", "b");

		var other = new SpoolHarness();
		using var without = await StartAsync(other);
		await without.AppendAsync(SpoolHarness.Batch("a"), CancellationToken.None);
		other.Time.Advance(Age + TimeSpan.FromSeconds(1));
		await SpoolHarness.DrainAsync(without);
		(await without.DeadLetters!.ReadAsync(10, CancellationToken.None)).Should().BeEmpty();
		without.Statistics.ExpiredRecords.Should().Be(1);
	}

	[Test]
	public async Task WithoutMaxAgeNothingExpires()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("old"), CancellationToken.None);
		h.Time.Advance(TimeSpan.FromDays(365));

		(await SpoolHarness.DrainAsync(spool)).Should().Equal("old");
		spool.Statistics.ExpiredRecords.Should().Be(0);
	}

	[Test]
	public async Task AnExpiredBatchStaysWhenItsLettersCannotBeKept()
	{
		var h = new SpoolHarness();
		using var spool = await StartAsync(h, DeadLetterReason.Expired);
		await spool.AppendAsync(SpoolHarness.Batch("a"), CancellationToken.None);
		h.Time.Advance(Age + TimeSpan.FromSeconds(1));
		h.Faulty.Fail("Open", "dlq", count: 1000, exception: new System.IO.IOException("disk"));
		h.Faulty.Fail("Create", "dlq", count: 1000, exception: new System.IO.IOException("disk"));

		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
		var lease = await Task.Run(async () =>
		{
			try
			{
				return await spool.LeaseAsync(cts.Token);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
		});

		lease.Should().BeNull();
		spool.Statistics.ExpiredRecords.Should().Be(0);
		spool.Statistics.PendingRecords.Should().Be(1, "what could not be kept is not thrown away");
	}

	[Test]
	public async Task ABacklogBehindAnOpenCircuitExpiresWhileTheCircuitStaysOpen()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.MaxAge = Age;
			o.CircuitThreshold = 1;
			o.CircuitBackoff = TimeSpan.FromHours(1);
			o.CircuitBackoffMax = TimeSpan.FromHours(1);
			o.DeadLetterOn = DeadLetterReason.None;
		});
		await spool.AppendAsync(SpoolHarness.Batch("a"), CancellationToken.None);
		await spool.AppendAsync(SpoolHarness.Batch("b"), CancellationToken.None);
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Release(lease, true);
		lease.Batch.Dispose();
		spool.Statistics.Circuit.Should().Be(CircuitState.Open);

		using var cts = new CancellationTokenSource();
		var waiting = spool.LeaseAsync(cts.Token).AsTask();
		await Task.Delay(50);
		h.Time.Advance(Age + TimeSpan.FromSeconds(1));
		for (var i = 0; i < 200 && spool.Statistics.ExpiredRecords < 2; i++)
			await Task.Delay(25);

		spool.Statistics.ExpiredRecords.Should().Be(2, "the backlog was older than MaxAge long before the circuit would let a probe through");
		spool.Statistics.Circuit.Should().Be(CircuitState.Open);
		cts.Cancel();
		var ended = async () => await waiting;
		await ended.Should().ThrowAsync<OperationCanceledException>();
	}
}
