// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>A batch that was just appended is leased from memory, with its events, and without a read from disk.</summary>
public class DiskSpoolHotCacheTests
{
	private static RecordBatch WithEvents(params string[] records)
	{
		var plain = SpoolHarness.Batch(records);
		return new RecordBatch(plain.Body, plain.Ends.ToArray(), records.Clone() as object[]);
	}

	private static Task<DiskSpool> StartAsync(SpoolHarness h, long hot = 1024 * 1024) => h.StartAsync(o => o.HotCacheMaxBytes = hot);

	[Test]
	public async Task AHotBatchIsLeasedWithoutAReadAndKeepsItsEvents()
	{
		var h = new SpoolHarness();
		using var spool = await StartAsync(h);
		await spool.AppendAsync(WithEvents("a", "bb"), CancellationToken.None);
		spool.Statistics.HotBytes.Should().Be(3);
		h.Faulty.Fail("Read", "segments", count: 100);

		var lease = (await spool.LeaseAsync(CancellationToken.None))!;

		SpoolHarness.Records(lease.Batch).Should().Equal("a", "bb");
		lease.Batch.Events.Should().Equal("a", "bb");
		spool.Statistics.HotBytes.Should().Be(0);
		spool.Complete(lease, SpoolHarness.All(2, RecordResult.Done), false);
		lease.Batch.Dispose();
	}

	[Test]
	public async Task ABatchOverTheBudgetIsReadFromDiskWithTheSameBytesAndNoEvents()
	{
		var h = new SpoolHarness();
		using var spool = await StartAsync(h, hot: 4);
		await spool.AppendAsync(WithEvents("a", "bb"), CancellationToken.None);
		await spool.AppendAsync(WithEvents("cccc"), CancellationToken.None);
		spool.Statistics.HotBytes.Should().Be(3);

		var first = (await spool.LeaseAsync(CancellationToken.None))!;
		var second = (await spool.LeaseAsync(CancellationToken.None))!;

		first.Batch.Events.Should().NotBeNull();
		second.Batch.Events.Should().BeNull();
		SpoolHarness.Records(second.Batch).Should().Equal("cccc");
	}

	[Test]
	public async Task AReleasedBatchComesBackFromDiskAndARestartHasNoEvents()
	{
		var h = new SpoolHarness();
		using (var spool = await StartAsync(h))
		{
			await spool.AppendAsync(WithEvents("x", "y"), CancellationToken.None);
			var lease = (await spool.LeaseAsync(CancellationToken.None))!;
			spool.Release(lease, false);
			lease.Batch.Dispose();

			var again = (await spool.LeaseAsync(CancellationToken.None))!;
			again.Batch.Events.Should().BeNull();
			SpoolHarness.Records(again.Batch).Should().Equal("x", "y");
		}

		using var restarted = await StartAsync(h);
		var batch = (await restarted.LeaseAsync(CancellationToken.None))!;
		batch.Batch.Events.Should().BeNull();
		SpoolHarness.Records(batch.Batch).Should().Equal("x", "y");
	}

	[Test]
	public async Task HotBytesAreGivenBackOnEvictionExpiryAndDispose()
	{
		var h = new SpoolHarness();
		var spool = await h.StartAsync(o =>
		{
			o.HotCacheMaxBytes = 1024 * 1024;
			o.MaxAge = TimeSpan.FromMinutes(1);
			o.FullMode = SpoolFullMode.DropOldest;
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 16 * 1024;
		});
		await spool.AppendAsync(WithEvents("old"), CancellationToken.None);
		h.Time.Advance(TimeSpan.FromMinutes(2));
		(await SpoolHarness.DrainAsync(spool)).Should().BeEmpty();
		spool.Statistics.HotBytes.Should().Be(0);

		var filler = new string('f', 200);
		for (var i = 0; i < 200; i++)
			await spool.AppendAsync(WithEvents(filler), CancellationToken.None);
		spool.Statistics.EvictedRecords.Should().BeGreaterThan(0);
		spool.Statistics.HotBytes.Should().Be(spool.Statistics.PendingRecords * filler.Length);

		spool.Dispose();
		spool.Statistics.HotBytes.Should().Be(0);
	}
}
