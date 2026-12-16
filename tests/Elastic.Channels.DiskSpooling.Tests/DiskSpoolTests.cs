// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;
using TUnit.Core;

namespace Elastic.Channels.DiskSpooling.Tests;

public class DiskSpoolTests
{
	[Test]
	public async Task ABatchComesBackAsItWasWritten()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		(await spool.AppendAsync(SpoolHarness.Batch("{\"a\":1}\n", "{\"b\":2}\n"), CancellationToken.None)).Should().Be(SpoolAppend.Appended);

		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		SpoolHarness.Records(lease.Batch).Should().Equal("{\"a\":1}\n", "{\"b\":2}\n");
		spool.Complete(lease, SpoolHarness.All(2, RecordResult.Done), false);
		spool.Statistics.DoneRecords.Should().Be(2);
		spool.Statistics.PendingRecords.Should().Be(0);
	}

	[Test]
	public async Task AfterARestartTheBatchesThatDidNotEndComeBackInOrder()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
		{
			foreach (var r in new[] { "one", "two", "three" })
				await first.AppendAsync(SpoolHarness.Batch(r), CancellationToken.None);
			var lease = (await first.LeaseAsync(CancellationToken.None))!;
			first.Complete(lease, SpoolHarness.All(1, RecordResult.Done), false);
		}
		using var second = await h.StartAsync();
		second.Statistics.RecoveredRecords.Should().Be(2);
		(await SpoolHarness.DrainAsync(second)).Should().Equal("two", "three");
	}

	[Test]
	public async Task ARecoveryThatRunsTwiceFindsTheSame()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
			await first.AppendAsync(SpoolHarness.Batch("a", "b"), CancellationToken.None);
		var spool = new DiskSpool(h.Options());
		var a = await spool.RecoverAsync(CancellationToken.None);
		var b = await spool.RecoverAsync(CancellationToken.None);
		a.Records.Should().Be(2);
		b.Records.Should().Be(a.Records);
		spool.Dispose();
	}

	[Test]
	public async Task ATornLastFrameIsCutOffAndTheFramesBeforeItSurvive()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
		{
			await first.AppendAsync(SpoolHarness.Batch("keep"), CancellationToken.None);
			await first.AppendAsync(SpoolHarness.Batch("torn-away"), CancellationToken.None);
		}
		var file = h.SegmentFiles().Single();
		var bytes = h.Fs.File.ReadAllBytes(file);
		h.Fs.File.WriteAllBytes(file, bytes.AsSpan(0, bytes.Length - 3).ToArray());

		using var second = await h.StartAsync();
		second.Statistics.TruncatedBytes.Should().BeGreaterThan(0);
		(await SpoolHarness.DrainAsync(second)).Should().Equal("keep");
		h.Fs.FileInfo.New(file).Length.Should().Be(bytes.Length - (SpoolFormatSize("torn-away", 1)), "the file ends where the last whole frame ends");
	}

	private static int SpoolFormatSize(string record, int count) => SpoolFormat.FrameLength(count, record.Length);

	[Test]
	public async Task AFrameWithAFlippedBitIsSkippedAndCounted()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
		{
			await first.AppendAsync(SpoolHarness.Batch("first"), CancellationToken.None);
			await first.AppendAsync(SpoolHarness.Batch("second"), CancellationToken.None);
			await first.AppendAsync(SpoolHarness.Batch("third"), CancellationToken.None);
		}
		var file = h.SegmentFiles().Single();
		var bytes = h.Fs.File.ReadAllBytes(file);
		var at = SpoolFormat.HeaderSize + SpoolFormat.FrameLength(1, "first".Length) + SpoolFormat.FramePrefixSize + 4 + 2;
		bytes[at] ^= 0xFF;
		h.Fs.File.WriteAllBytes(file, bytes);

		using var second = await h.StartAsync();
		second.Statistics.CorruptBatches.Should().Be(1);
		(await SpoolHarness.DrainAsync(second)).Should().Equal("first", "third");
	}

	[Test]
	public async Task ASegmentThatIsNotOursIsQuarantined()
	{
		var h = new SpoolHarness();
		h.Fs.AddFile($"{SpoolHarness.Directory}/segments/0000000000000007.seg", new System.IO.Abstractions.TestingHelpers.MockFileData(new byte[200]));
		using var spool = await h.StartAsync();
		spool.Statistics.QuarantinedSegments.Should().Be(1);
		h.Fs.AllFiles.Should().Contain(f => f.Contains("quarantine"));
		h.SegmentFiles().Should().BeEmpty();
	}

	[Test]
	public async Task OnlyOneSpoolHoldsADirectory()
	{
		var h = new SpoolHarness();
		using var first = await h.StartAsync();
		var second = new DiskSpool(h.Options());
		var recover = async () => await second.RecoverAsync(CancellationToken.None);
		await recover.Should().ThrowAsync<InvalidOperationException>().WithMessage("*in use by another spool*");
	}

	[Test]
	public async Task ASegmentClosesWhenTheNextBatchWouldTakeItPastItsSize()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		var big = new string('x', 300);
		for (var i = 0; i < 8; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
		h.SegmentFiles().Count().Should().BeGreaterThan(1);
		h.SegmentFiles().Select(f => h.Fs.FileInfo.New(f).Length).Should().OnlyContain(l => l <= 1024);
	}

	[Test]
	public async Task AClosedSegmentIsDeletedOnceItsFramesEndedAndTheCheckpointPassedIt()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		var big = new string('x', 300);
		for (var i = 0; i < 8; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
		var before = h.SegmentFiles().Count();
		(await SpoolHarness.DrainAsync(spool)).Should().HaveCount(8);
		h.SegmentFiles().Count().Should().BeLessThan(before);
		spool.Checkpointed.Should().Be(spool.Commit);
	}

	[Test]
	public async Task ASegmentIsNotDeletedBeforeTheCheckpointPassedIt()
	{
		var h = new SpoolHarness();
		// the checkpoint is written once a minute: a segment that ended must wait for it, or force it, and never leave the checkpoint behind
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.CheckpointInterval = TimeSpan.FromMinutes(1);
		});
		var big = new string('x', 300);
		for (var i = 0; i < 6; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
		await SpoolHarness.DrainAsync(spool);
		foreach (var file in h.SegmentFiles())
		{
			var sequence = long.Parse(Path.GetFileNameWithoutExtension(file), System.Globalization.CultureInfo.InvariantCulture);
			(sequence >= spool.Checkpointed.Segment).Should().BeTrue("a segment before the checkpoint is gone");
		}
	}

	[Test]
	public async Task OneBadCheckpointSlotIsNotTheEndOfTheCheckpoint()
	{
		var h = new SpoolHarness();
		using (var first = await h.StartAsync())
		{
			for (var i = 0; i < 4; i++)
				await first.AppendAsync(SpoolHarness.Batch($"r{i}"), CancellationToken.None);
			for (var i = 0; i < 3; i++)
			{
				var lease = (await first.LeaseAsync(CancellationToken.None))!;
				first.Complete(lease, SpoolHarness.All(1, RecordResult.Done), false);
			}
		}
		// the newest slot is damaged: the other one still says where an earlier run was, so at most some records are sent again
		var path = $"{SpoolHarness.Directory}/checkpoint";
		var bytes = h.Fs.File.ReadAllBytes(path);
		var slot = Enumerable.Range(0, 2).OrderByDescending(s => BitConverter.ToUInt64(bytes, s * 64 + 8)).First();
		bytes[slot * 64 + 20] ^= 0xFF;
		h.Fs.File.WriteAllBytes(path, bytes);

		using var second = await h.StartAsync();
		var again = await SpoolHarness.DrainAsync(second);
		again.Should().Contain("r3").And.HaveCountGreaterThanOrEqualTo(1);
		again.Last().Should().Be("r3");
	}

	[Test]
	public async Task ARejectedRecordIsHandedToTheCallbackOnceAndCounted()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("ok", "bad", "late"), CancellationToken.None);
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, [RecordResult.Done, RecordResult.Reject(400, "{\"reason\":\"no\"}"u8.ToArray()), new RecordResult(RecordOutcome.Exhausted)], false);

		h.Ended.Should().HaveCount(2);
		h.Ended[0].Outcome.Should().Be(RecordOutcome.Reject);
		h.Ended[0].Status.Should().Be(400);
		System.Text.Encoding.UTF8.GetString(h.Ended[0].Record.Span).Should().Be("bad");
		System.Text.Encoding.UTF8.GetString(h.Ended[0].Error.Span).Should().Be("{\"reason\":\"no\"}");
		spool.Statistics.RejectedRecords.Should().Be(1);
		spool.Statistics.ExhaustedRecords.Should().Be(1);
	}

	[Test]
	public async Task ABatchWhoseRequestFailedAsAWholeDoesNotEndEvenIfTheCallerSaysItRanOutOfRetries()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("a", "b"), CancellationToken.None);
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, SpoolHarness.All(2, new RecordResult(RecordOutcome.Exhausted)), true);
		spool.Statistics.PendingRecords.Should().Be(2);
		spool.Statistics.ExhaustedRecords.Should().Be(0);
		h.Ended.Should().BeEmpty();
		(await SpoolHarness.DrainAsync(spool)).Should().Equal("a", "b");
	}

	[Test]
	public async Task AReleasedBatchIsLeasedAgainFromDisk()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("again"), CancellationToken.None);
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Release(lease, false);
		var second = (await spool.LeaseAsync(CancellationToken.None))!;
		SpoolHarness.Records(second.Batch).Should().Equal("again");
		spool.Complete(second, SpoolHarness.All(1, RecordResult.Done), false);
	}

	[Test]
	public async Task CompleteAddingEndsTheLeasesOnceEverythingEnded()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("last"), CancellationToken.None);
		spool.CompleteAdding();
		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, SpoolHarness.All(1, RecordResult.Done), false);
		(await spool.LeaseAsync(CancellationToken.None)).Should().BeNull();
	}

	[Test]
	public async Task InWaitModeTheDirectoryNeverTakesMoreThanMaxBytesAndAppendsWaitForRoom()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 4096;
			o.DeadLetterOn = DeadLetterReason.None;
		});
		var big = new string('x', 400);
		var appended = 0;
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
		try
		{
			for (var i = 0; i < 50; i++)
			{
				await spool.AppendAsync(SpoolHarness.Batch(big), cts.Token);
				appended++;
				h.BytesOnDisk().Should().BeLessThanOrEqualTo(4096);
			}
		}
		catch (OperationCanceledException)
		{
			// the spool was full and waited, as it should
		}
		appended.Should().BeLessThan(50);
		h.BytesOnDisk().Should().BeGreaterThan(2048, "the measure sees the files, or the limit proves nothing");
		h.BytesOnDisk().Should().BeLessThanOrEqualTo(4096);

		var waiting = spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None).AsTask();
		await Task.Delay(50);
		waiting.IsCompleted.Should().BeFalse();
		// one frame ending frees nothing, a segment goes when all its frames ended: the first segment holds two
		for (var i = 0; i < 2; i++)
		{
			var lease = (await spool.LeaseAsync(CancellationToken.None))!;
			spool.Complete(lease, SpoolHarness.All(1, RecordResult.Done), false);
		}
		(await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(SpoolAppend.Appended);
		h.BytesOnDisk().Should().BeLessThanOrEqualTo(4096);
	}

	[Test]
	public async Task DropNewestExportsFromMemoryAndKeepsTheOldBatches()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 4096;
			o.DeadLetterOn = DeadLetterReason.None;
			o.FullMode = SpoolFullMode.DropNewest;
		});
		var big = new string('x', 400);
		var results = new System.Collections.Generic.List<SpoolAppend>();
		for (var i = 0; i < 20; i++)
			results.Add(await spool.AppendAsync(SpoolHarness.Batch(big + i), CancellationToken.None));
		results.Should().Contain(SpoolAppend.NotDurable);
		results.First().Should().Be(SpoolAppend.Appended);
		spool.Statistics.NotDurableBatches.Should().Be(results.Count(r => r == SpoolAppend.NotDurable));
		h.BytesOnDisk().Should().BeLessThanOrEqualTo(4096);
		(await SpoolHarness.DrainAsync(spool))[0].Should().Be(big + 0);
	}

	[Test]
	public async Task DropOldestEvictsTheOldestSegmentsAndCountsTheirRecords()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 4096;
			o.DeadLetterOn = DeadLetterReason.None;
			o.FullMode = SpoolFullMode.DropOldest;
		});
		var big = new string('x', 400);
		for (var i = 0; i < 20; i++)
		{
			(await spool.AppendAsync(SpoolHarness.Batch(big + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None)).Should().Be(SpoolAppend.Appended);
			h.BytesOnDisk().Should().BeLessThanOrEqualTo(4096);
		}
		spool.Statistics.EvictedRecords.Should().BeGreaterThan(0);
		var left = await SpoolHarness.DrainAsync(spool);
		left.Last().Should().Be(big + "19", "the newest survive");
		(left.Count + spool.Statistics.EvictedRecords).Should().Be(20, "every record is either still there or counted as evicted");
	}

	[Test]
	public void ABatchThatCanNeverFitIsNotDurable()
	{
		var h = new SpoolHarness();
		var spool = new DiskSpool(h.Options(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 2048;
			o.DeadLetterOn = DeadLetterReason.None;
		}));
		spool.RecoverAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
		spool.AppendAsync(SpoolHarness.Batch(new string('x', 3000)), CancellationToken.None).AsTask().GetAwaiter().GetResult().Should().Be(SpoolAppend.NotDurable);
		spool.Dispose();
	}

	[Test]
	public void TheOptionsRejectWhatCannotWork()
	{
		var h = new SpoolHarness();
		((Action)(() => h.Options(o => o.MaxBytes = o.SegmentMaxBytes).Validate())).Should().Throw<ArgumentOutOfRangeException>();
		((Action)(() => h.Options(o => o.Directory = "").Validate())).Should().Throw<ArgumentException>();
		((Action)(() => h.Options(o => o.CircuitThreshold = 0).Validate())).Should().Throw<ArgumentOutOfRangeException>();
		((Action)(() => _ = new DiskSpool(h.Options(o => o.CircuitBackoffMax = TimeSpan.Zero)))).Should().Throw<ArgumentOutOfRangeException>();
	}
}

/// <summary>What a host that drives the spool itself, without a channel, relies on.</summary>
public class DiskSpoolHostSurfaceTests
{
	[Test]
	public async Task OpenRecoversAndTheCountersFollowWhatHappens()
	{
		var h = new SpoolHarness();
		using (var first = DiskSpool.Open(h.Options()))
		{
			await first.AppendAsync(SpoolHarness.Batch("a", "b"), CancellationToken.None);
			first.RecordsAppended.Should().Be(2);
		}
		using var spool = DiskSpool.Open(h.Options());
		spool.Statistics.RecoveredRecords.Should().Be(2, "Open already recovered");
		spool.SegmentCount.Should().Be(1);
		spool.InFlightFrames.Should().Be(0);

		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.InFlightFrames.Should().Be(1);
		var before = spool.Committed;
		spool.Complete(lease, SpoolHarness.All(2, RecordResult.Done), false);
		spool.InFlightFrames.Should().Be(0);
		spool.Committed.Should().BeGreaterThan(before);

		spool.CompleteWriting();
		(await spool.LeaseAsync(CancellationToken.None)).Should().BeNull("the writer is done and everything ended");
	}

	[Test]
	public async Task DroppedRecordsCountsWhatDidNotGetOnDisk()
	{
		var h = new SpoolHarness();
		using var spool = DiskSpool.Open(h.Options(o =>
		{
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 4096;
			o.DeadLetterOn = DeadLetterReason.None;
			o.FullMode = SpoolFullMode.DropNewest;
		}));
		for (var i = 0; i < 12; i++)
			await spool.AppendAsync(SpoolHarness.Batch(new string('x', 400), "y"), CancellationToken.None);
		spool.DroppedRecords.Should().Be(2 * spool.Statistics.NotDurableBatches);
		spool.DroppedRecords.Should().BeGreaterThan(0);
		(spool.RecordsAppended + spool.DroppedRecords).Should().Be(24);
	}

	[Test]
	public void OpenOnALockedDirectoryFailsAndLeavesNothingHeld()
	{
		var h = new SpoolHarness();
		using var first = DiskSpool.Open(h.Options());
		var act = () => DiskSpool.Open(h.Options());
		act.Should().Throw<InvalidOperationException>().WithMessage("*in use by another spool*");
	}
}
