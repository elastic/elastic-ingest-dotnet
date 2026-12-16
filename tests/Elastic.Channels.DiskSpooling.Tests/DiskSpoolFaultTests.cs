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
