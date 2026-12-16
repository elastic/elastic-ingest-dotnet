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
using TUnit.Core;

namespace Elastic.Channels.DiskSpooling.Tests;

public class DeadLetterTests
{
	private static string Text(ReadOnlyMemory<byte> bytes) => Encoding.UTF8.GetString(bytes.Span);

	private static async Task EndAsync(DiskSpool spool, params RecordResult[] results)
	{
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, results, false);
		lease.Batch.Dispose();
	}

	[Test]
	public async Task ARejectedAndAnExhaustedRecordAreKeptWithWhyAndTheErrorAndNothingElseIs()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("ok", "bad", "late"), CancellationToken.None);
		await EndAsync(spool, RecordResult.Done, RecordResult.Reject(400, "{\"reason\":\"no\"}"u8.ToArray()), new RecordResult(RecordOutcome.Exhausted));

		spool.Statistics.DeadLetteredRecords.Should().Be(2);
		var letters = await spool.DeadLetters!.ReadAsync(10, CancellationToken.None);
		letters.Should().HaveCount(2);
		letters[0].Reason.Should().Be(DeadLetterReason.Rejected);
		letters[0].Status.Should().Be(400);
		Text(letters[0].Record).Should().Be("bad");
		Text(letters[0].Error).Should().Be("{\"reason\":\"no\"}");
		letters[0].Origin.Offset.Should().BeGreaterThan(0);
		letters[0].At.Should().Be(h.Time.GetUtcNow());
		letters[1].Reason.Should().Be(DeadLetterReason.Exhausted);
		Text(letters[1].Record).Should().Be("late");
	}

	[Test]
	public async Task OnlyTheReasonsThatWereAskedForAreKept()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.DeadLetterOn = DeadLetterReason.Exhausted);
		await spool.AppendAsync(SpoolHarness.Batch("bad", "late"), CancellationToken.None);
		await EndAsync(spool, RecordResult.Reject(400), new RecordResult(RecordOutcome.Exhausted));
		(await spool.DeadLetters!.ReadAsync(10, CancellationToken.None)).Select(l => Text(l.Record)).Should().Equal("late");
	}

	[Test]
	public async Task ThereIsNoQueueWhenItIsTurnedOff()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.DeadLetterOn = DeadLetterReason.None);
		spool.DeadLetters.Should().BeNull();
		await spool.AppendAsync(SpoolHarness.Batch("bad"), CancellationToken.None);
		await EndAsync(spool, RecordResult.Reject(400));
		spool.Statistics.RejectedRecords.Should().Be(1);
		h.Fs.AllDirectories.Should().NotContain(d => d.Contains("dlq"));
	}

	[Test]
	public async Task LettersSurviveARestartUntilTheyAreAcknowledged()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
		{
			await first.AppendAsync(SpoolHarness.Batch("a", "b"), CancellationToken.None);
			await EndAsync(first, RecordResult.Reject(400), RecordResult.Reject(409));
			var read = await first.DeadLetters!.ReadAsync(10, CancellationToken.None);
			read.Should().HaveCount(2);
			(await first.DeadLetters.ReadAsync(10, CancellationToken.None)).Should().BeEmpty("a letter that was read is not handed out again in this run");
		}
		using var second = await h.StartAsync();
		var letters = await second.DeadLetters!.ReadAsync(10, CancellationToken.None);
		letters.Select(l => Text(l.Record)).Should().Equal("a", "b");
		await second.DeadLetters.AcknowledgeAsync(letters, CancellationToken.None);
		second.DeadLetters.Count.Should().Be(0);
		second.Dispose();
		using var third = await h.StartAsync();
		(await third.DeadLetters!.ReadAsync(10, CancellationToken.None)).Should().BeEmpty();
	}

	[Test]
	public async Task AReplayedLetterIsInTheSpoolAgainAsItWasSent()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("fixme", "never"), CancellationToken.None);
		await EndAsync(spool, RecordResult.Reject(400), RecordResult.Reject(400));

		var put = await spool.DeadLetters!.ReplayAsync(10, l => Text(l.Record) == "fixme", CancellationToken.None);
		put.Should().Be(1);
		spool.DeadLetters.Count.Should().Be(0, "a letter that was looked at is done with, wanted or not");
		(await SpoolHarness.DrainAsync(spool)).Should().Equal("fixme");
	}

	[Test]
	public async Task TheLetterIsOnTheDeviceBeforeTheBatchEnds()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("bad"), CancellationToken.None);
		// the queue cannot be written: the batch must not end, or the record would be nowhere
		h.Faulty.Fail("Write", "/dlq/", count: 1000);
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, [RecordResult.Reject(400)], false);
		spool.Statistics.PendingRecords.Should().Be(1, "the batch is still there");
		spool.Statistics.RejectedRecords.Should().Be(0);
		h.Ended.Should().BeEmpty("it did not end");

		h.Faulty.ClearFaults();
		h.Time.Advance(TimeSpan.FromMinutes(5));
		var again = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(again, [RecordResult.Reject(400)], false);
		spool.Statistics.PendingRecords.Should().Be(0);
		spool.DeadLetters!.Count.Should().Be(1);
	}

	[Test]
	public async Task ACrashAfterTheLetterAndBeforeTheCheckpointKeepsTheLetterAndSendsTheBatchAgain()
	{
		var h = new SpoolHarness();
		var spool = await h.StartAsync(o => o.CheckpointInterval = TimeSpan.FromHours(1));
		await spool.AppendAsync(SpoolHarness.Batch("bad"), CancellationToken.None);
		await EndAsync(spool, RecordResult.Reject(400));
		h.Faulty.CrashMachine();

		using var second = await h.StartAsync();
		(await second.DeadLetters!.ReadAsync(10, CancellationToken.None)).Should().HaveCount(1, "the letter was synced before the batch ended");
		second.Statistics.RecoveredRecords.Should().Be(1, "the checkpoint was behind: the record is sent again, and refused again");
	}

	[Test]
	public async Task TheQueueDropsItsOldestLettersWhenItIsFullAndCountsThem()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 2048;
			o.MaxBytes = 64 * 1024;
			o.DeadLetterMaxBytes = 4096;
		});
		var big = new string('x', 500);
		for (var i = 0; i < 12; i++)
		{
			await spool.AppendAsync(SpoolHarness.Batch(big + i), CancellationToken.None);
			await EndAsync(spool, RecordResult.Reject(400));
		}
		spool.Statistics.DeadLettersDropped.Should().BeGreaterThan(0);
		var letters = await spool.DeadLetters!.ReadAsync(100, CancellationToken.None);
		(letters.Count + spool.Statistics.DeadLettersDropped).Should().Be(12);
		Text(letters[letters.Count - 1].Record).Should().Be(big + 11, "the newest are kept");
		h.BytesOnDisk().Should().BeLessThanOrEqualTo(64 * 1024);
	}

	[Test]
	public async Task AnEvictedRecordIsADeadLetterWhenAskedForAndNeverEvictedSilently()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 8192;
			o.DeadLetterMaxBytes = 4096;
			o.FullMode = SpoolFullMode.DropOldest;
			o.DeadLetterOn = DeadLetterReason.Evicted;
		});
		var big = new string('x', 400);
		for (var i = 0; i < 20; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None);
		spool.Statistics.EvictedRecords.Should().BeGreaterThan(0);
		spool.Statistics.DeadLetteredRecords.Should().Be(spool.Statistics.EvictedRecords, "every evicted record has a letter");
		var letters = await spool.DeadLetters!.ReadAsync(100, CancellationToken.None);
		letters.Should().OnlyContain(l => l.Reason == DeadLetterReason.Evicted);
		(letters.Count + spool.Statistics.DeadLettersDropped).Should().Be(spool.Statistics.EvictedRecords, "a letter is in the queue or counted as dropped from it");
		var order = letters.Select(l => Text(l.Record)).ToArray();
		order.Should().BeInAscendingOrder("the oldest went first");
		h.BytesOnDisk().Should().BeLessThanOrEqualTo(8192, "MaxBytes covers the queue too");
	}

	[Test]
	public void TheQueueCountsInMaxBytesSoTheSpoolNeedsRoomForBoth()
	{
		var h = new SpoolHarness();
		var act = () => h.Options(o =>
		{
			o.SegmentMaxBytes = 4096;
			o.MaxBytes = 9000;
			o.DeadLetterMaxBytes = 4096;
		}).Validate();
		act.Should().Throw<ArgumentOutOfRangeException>();
	}
}
