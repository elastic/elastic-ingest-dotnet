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

/// <summary>The disk misbehaves, and the spool keeps what it promised.</summary>
public class DiskSpoolFaultTests
{
	[Test]
	public async Task AFailedWriteIsNotDurableAndTheNextBatchIsFine()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("one"), CancellationToken.None);
		h.Faulty.Fail("Write", "/segments/");
		(await spool.AppendAsync(SpoolHarness.Batch("lost"), CancellationToken.None)).Should().Be(SpoolAppend.NotDurable);
		(await spool.AppendAsync(SpoolHarness.Batch("two"), CancellationToken.None)).Should().Be(SpoolAppend.Appended);
		spool.Statistics.WriteFailures.Should().Be(1);
		(await SpoolHarness.DrainAsync(spool)).Should().Equal("one", "two");
	}

	[Test]
	public async Task AFullVolumeLeavesNoHalfFrameBehind()
	{
		var h = new SpoolHarness();
		using (var spool = await h.StartAsync())
		{
			await spool.AppendAsync(SpoolHarness.Batch("before"), CancellationToken.None);
			h.Faulty.Quota = h.Faulty.VolumeBytesForTests() + 40;
			(await spool.AppendAsync(SpoolHarness.Batch(new string('x', 300)), CancellationToken.None)).Should().Be(SpoolAppend.NotDurable);
			h.Faulty.Quota = null;
			await spool.AppendAsync(SpoolHarness.Batch("after"), CancellationToken.None);
		}
		using var second = await h.StartAsync();
		(await SpoolHarness.DrainAsync(second)).Should().Equal("before", "after");
		second.Statistics.CorruptBatches.Should().Be(0);
	}

	[Test]
	public async Task ASegmentStaysWhileTheCheckpointThatPassesItCannotBeMadeDurable()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		var big = new string('x', 300);
		for (var i = 0; i < 6; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
		var segments = h.SegmentFiles().ToArray();
		segments.Length.Should().BeGreaterThan(1);

		h.Faulty.Fail("Sync", "checkpoint", count: 1000);
		await SpoolHarness.DrainAsync(spool);
		h.SegmentFiles().Should().Contain(segments.First(), "its frames ended, but the checkpoint that passes it is not on the device");

		h.Faulty.ClearFaults();
		var tail = await spool.AppendAsync(SpoolHarness.Batch("later"), CancellationToken.None);
		tail.Should().Be(SpoolAppend.Appended);
		await SpoolHarness.DrainAsync(spool);
		h.SegmentFiles().Should().NotContain(segments.First(), "once the checkpoint is durable the segment goes");
	}

	[Test]
	public async Task ALeftoverSegmentThatCouldNotBeDeletedIsDeletedByTheNextRun()
	{
		var h = new SpoolHarness();
		using (var spool = await h.StartAsync(o => o.SegmentMaxBytes = 1024))
		{
			var big = new string('x', 300);
			for (var i = 0; i < 6; i++)
				await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
			h.Faulty.Fail("Delete", ".seg", count: 1000);
			await SpoolHarness.DrainAsync(spool);
			h.SegmentFiles().Count().Should().BeGreaterThan(1);
		}
		h.Faulty.ClearFaults();
		using var second = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		second.Statistics.RecoveredRecords.Should().Be(0);
		h.SegmentFiles().Count().Should().BeLessThanOrEqualTo(1);
	}

	[Test]
	public async Task ACrashOfTheMachineLosesNothingThatWasSyncedPerBatch()
	{
		var h = new SpoolHarness();
		var spool = await h.StartAsync(o => o.Durability = SpoolDurability.FsyncPerBatch);
		foreach (var r in new[] { "a", "b", "c" })
			await spool.AppendAsync(SpoolHarness.Batch(r), CancellationToken.None);
		h.Faulty.CrashMachine();
		using var second = await h.StartAsync();
		(await SpoolHarness.DrainAsync(second)).Should().Equal("a", "b", "c");
	}

	[Test]
	public async Task ACrashOfTheMachineWithoutFsyncLosesTheTailAndNeverTheOrder()
	{
		var h = new SpoolHarness();
		var spool = await h.StartAsync(o => o.Durability = SpoolDurability.OsBuffered);
		var written = Enumerable.Range(0, 10).Select(i => $"record-{i}").ToArray();
		foreach (var r in written)
			await spool.AppendAsync(SpoolHarness.Batch(r), CancellationToken.None);
		// the device kept the start of the unsynced tail, up to the middle of a frame
		h.Faulty.CrashMachine((_, unsynced) => unsynced - 7);
		using var second = await h.StartAsync(o => o.Durability = SpoolDurability.OsBuffered);
		var back = await SpoolHarness.DrainAsync(second);
		back.Should().Equal(written.Take(back.Count), "what survives is a prefix of what was written");
		back.Count.Should().BeLessThan(written.Length);
	}

	[Test]
	public async Task AReadThatFailsOnceIsMadeAgainBeforeABatchIsCalledCorrupt()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("once"), CancellationToken.None);
		h.Faulty.Fail("Read", ".seg", count: 1);
		(await SpoolHarness.DrainAsync(spool)).Should().Equal("once");
		spool.Statistics.CorruptBatches.Should().Be(0);
	}

	[Test]
	public async Task AnUnreadableSegmentFileIsCountedAndTheRestKeepsGoing()
	{
		var h = new SpoolHarness();
		using (var spool = await h.StartAsync(o => o.SegmentMaxBytes = 1024))
		{
			var big = new string('x', 300);
			for (var i = 0; i < 4; i++)
				await spool.AppendAsync(SpoolHarness.Batch(big), CancellationToken.None);
		}
		h.Faulty.Fail("Read", "0000000000000001.seg", count: 1000);
		using var second = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		second.Statistics.QuarantinedSegments.Should().Be(1, "what cannot be read is kept for an operator");
		(await SpoolHarness.DrainAsync(second)).Should().NotBeEmpty("the segments after it are still sent");
	}
}

/// <summary>The cases the first fault tests left out: the process dies or the volume fills at the worst moment.</summary>
public class DiskSpoolFaultCaseTests
{
	private static async Task<(SpoolHarness H, DiskSpool Spool)> FilledAsync(Action<DiskSpoolOptions>? more = null)
	{
		var h = new SpoolHarness();
		var spool = await h.StartAsync(o =>
		{
			o.SegmentMaxBytes = 1024;
			more?.Invoke(o);
		});
		var big = new string('x', 300);
		for (var i = 0; i < 6; i++)
			await spool.AppendAsync(SpoolHarness.Batch(big + i), CancellationToken.None);
		return (h, spool);
	}

	[Test]
	public async Task ACrashBetweenTheCheckpointAndTheDeleteLeavesASegmentTheNextRunDeletes()
	{
		var (h, spool) = await FilledAsync();
		// the checkpoint is made durable, then the delete does not happen: the process dies in between
		h.Faulty.Fail("Delete", ".seg", count: 1000);
		await SpoolHarness.DrainAsync(spool);
		var leftover = h.SegmentFiles().ToArray();
		leftover.Length.Should().BeGreaterThan(1);
		h.Faulty.CrashMachine();
		h.Faulty.ClearFaults();

		using var second = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		second.Statistics.RecoveredRecords.Should().Be(0, "the checkpoint was durable: nothing is sent again");
		h.SegmentFiles().Count().Should().BeLessThanOrEqualTo(1, "what was only waiting to be deleted is deleted");
	}

	[Test]
	public async Task AFullVolumeWhileRollingKeepsTheBatchesThatWereWritten()
	{
		var (h, spool) = await FilledAsync();
		var before = h.BytesOnDisk();
		h.Faulty.Quota = before + 10;
		var result = await spool.AppendAsync(SpoolHarness.Batch(new string('y', 600)), CancellationToken.None);
		result.Should().Be(SpoolAppend.NotDurable);
		h.Faulty.Quota = null;
		spool.Dispose();

		using var second = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		second.Statistics.CorruptBatches.Should().Be(0);
		(await SpoolHarness.DrainAsync(second)).Should().HaveCount(6, "the six that were written, and nothing half written");
	}

	[Test]
	public async Task AFullVolumeWhileWritingTheCheckpointDoesNotLoseOrDeleteAnything()
	{
		var (h, spool) = await FilledAsync();
		h.Faulty.Quota = h.BytesOnDisk();
		var drained = await SpoolHarness.DrainAsync(spool);
		drained.Should().HaveCount(6);
		spool.Dispose();
		h.Faulty.Quota = null;

		using var second = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		// whatever the checkpoint reached, the next run sends at most what had not been checkpointed, and never loses a record that did not end
		(await SpoolHarness.DrainAsync(second)).Count.Should().BeLessThanOrEqualTo(6);
	}

	[Test]
	public async Task ADirectoryThatDisappearsMakesAppendsNotDurableInsteadOfThrowing()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("one"), CancellationToken.None);
		// one write fails, which drops the writer, and then the directory cannot be opened for writing at all
		h.Faulty.Fail("Write", "/segments/");
		h.Faulty.Fail("Open", "/segments/", count: 1000, exception: new UnauthorizedAccessException("read only"));
		(await spool.AppendAsync(SpoolHarness.Batch("two"), CancellationToken.None)).Should().Be(SpoolAppend.NotDurable);
		(await spool.AppendAsync(SpoolHarness.Batch("three"), CancellationToken.None)).Should().Be(SpoolAppend.NotDurable);
		spool.Statistics.WriteFailures.Should().BeGreaterThan(1);
		h.Faulty.ClearFaults();
		(await spool.AppendAsync(SpoolHarness.Batch("four"), CancellationToken.None)).Should().Be(SpoolAppend.Appended, "the disk is back");
	}

	[Test]
	public async Task ASecondRunAfterACrashInTheMiddleOfRecoveryFindsTheSame()
	{
		var (h, spool) = await FilledAsync();
		spool.Dispose();
		h.Faulty.Fail("SetLength", ".seg", count: 1);
		var a = new DiskSpool(h.Options(o => o.SegmentMaxBytes = 1024));
		var first = await a.RecoverAsync(CancellationToken.None);
		a.Dispose();
		using var b = await h.StartAsync(o => o.SegmentMaxBytes = 1024);
		b.Statistics.RecoveredRecords.Should().Be(first.Records, "recovery gives the same result however often it runs");
	}
}
