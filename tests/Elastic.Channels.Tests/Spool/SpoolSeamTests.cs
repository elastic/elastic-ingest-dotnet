// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Spool;
using TUnit.Core;

namespace Elastic.Channels.Tests.Spool;

/// <summary>A channel with a spool, against a spool that is only a list: the seam is what is under test, not a disk.</summary>
public class SpoolSeamTests
{
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

	// the ids a script rejects and the ids it never accepts (they are retried until the retries run out)
	private sealed record Script(int Count, HashSet<int> Reject, HashSet<int> Stuck);

	private static readonly Gen<Script> Scripts =
		from count in Gen.Int[1, 60]
		from reject in Gen.Int[0, count - 1].List[0, 8]
		from stuck in Gen.Int[0, count - 1].List[0, 8]
		select new Script(count, reject.ToHashSet(), stuck.Except(reject).ToHashSet());

	private static Task<SpoolResponse> Answer(Script s, int[] ids) =>
		Task.FromResult(new SpoolResponse
		{
			Reject = ids.Where(s.Reject.Contains).ToHashSet(),
			Retry = ids.Where(s.Stuck.Contains).ToHashSet()
		});

	[Test]
	public async Task EveryRecordEndsOnceAndTheSpoolIsEmptyAfterTheDrain()
	{
		await Scripts.SampleAsync(async script =>
		{
			var disk = new InMemoryDisk();
			var spool = new InMemoryChannelSpool(disk);
			using var channel = new SpoolChannel(SpoolChannel.Opts(spool), (ids, _) => Answer(script, ids));

			for (var i = 0; i < script.Count; i++)
				channel.TryWrite(new Item(i)).Should().BeTrue();
			(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();

			var ended = disk.Ended.Select(e => (Id: SpoolChannel.IdOf(e.Record), e.Outcome)).ToArray();
			ended.Select(e => e.Id).OrderBy(i => i).Should().Equal(Enumerable.Range(0, script.Count), "every record ends, once");
			ended.Where(e => e.Outcome == RecordOutcome.Reject).Select(e => e.Id).Should().BeEquivalentTo(script.Reject);
			ended.Where(e => e.Outcome == RecordOutcome.Exhausted).Select(e => e.Id).Should().BeEquivalentTo(script.Stuck);
			ended.Count(e => e.Outcome == RecordOutcome.Done).Should().Be(script.Count - script.Reject.Count - script.Stuck.Count);
			disk.DeadLetters.Select(d => SpoolChannel.IdOf(d.Record)).Should().BeEquivalentTo(script.Reject.Union(script.Stuck));
			disk.Pending.Should().Be(0);
			channel.InflightEvents.Should().Be(0);
		}, iter: 40);
	}

	[Test]
	public async Task TheBytesOnTheWireAreTheBytesWrittenAndARetryIsASubsetOfThem()
	{
		await Scripts.SampleAsync(async script =>
		{
			var disk = new InMemoryDisk();
			using var channel = new SpoolChannel(SpoolChannel.Opts(new InMemoryChannelSpool(disk)), (ids, _) => Answer(script, ids));
			for (var i = 0; i < script.Count; i++)
				channel.TryWrite(new Item(i));
			(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();

			foreach (var call in channel.Calls)
			{
				var text = System.Text.Encoding.ASCII.GetString(call.Body);
				text.Should().Be(string.Concat(call.Ids.Select(id => $"{id}\n")), "the body is the records, in order, whatever the slices");
				call.Hot.Should().BeTrue("the events of a batch are in memory until the process restarts");
			}
			// a retry sends only records that were asked for again, and they were asked for in the call before it
			var first = channel.Calls.SelectMany(c => c.Ids).GroupBy(i => i).ToDictionary(g => g.Key, g => g.Count());
			foreach (var id in Enumerable.Range(0, script.Count))
				first[id].Should().Be(script.Stuck.Contains(id) ? 3 : 1, "one attempt, and ExportMaxRetries more for a record that keeps being retried");
		}, iter: 30);
	}

	[Test]
	public async Task TheMemoryOfEveryLeasedBatchIsGivenBackWhenItsExportEnded()
	{
		await Scripts.SampleAsync(async script =>
		{
			var spool = new InMemoryChannelSpool(new InMemoryDisk());
			using var channel = new SpoolChannel(SpoolChannel.Opts(spool), (ids, _) => Answer(script, ids));
			for (var i = 0; i < script.Count; i++)
				channel.TryWrite(new Item(i));
			(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();

			spool.Leases.Should().BeGreaterThan(0);
			spool.LeasesDisposed.Should().Be(spool.Leases, "a leased batch that is not disposed is a buffer the pool never gets back");
		}, iter: 30);
	}

	[Test]
	public async Task AChannelThatCannotWriteRecordsRefusesASpoolWhenItIsCreated()
	{
		var options = ScriptedChannel.Opts(configure: o => o.BufferOptions.Spool = new InMemoryChannelSpool(new InMemoryDisk()));
		var create = () => new ScriptedChannel(options);
		create.Should().Throw<InvalidOperationException>().WithMessage("*does not support records*");
		await Task.CompletedTask;
	}

	[Test]
	public async Task ABacklogLeftByAnEarlierRunIsExportedWithoutAWrite()
	{
		await Gen.Int[1, 40].SampleAsync(async count =>
		{
			var disk = new InMemoryDisk();
			// first run: the destination never answers, so every appended batch stays in the spool
			var stuck = new TaskCompletionSource<SpoolResponse>();
			var abandoned = 0L;
			var first = SpoolChannel.Opts(new InMemoryChannelSpool(disk));
			first.ItemsAbandonedCallback = n => Interlocked.Add(ref abandoned, n);
			using (var run1 = new SpoolChannel(first, (_, ct) => stuck.Task.WaitAsync(ct)))
			{
				for (var i = 0; i < count; i++)
					run1.TryWrite(new Item(i));
				await WaitUntil(() => disk.FrameCount >= 1);
				await WaitUntil(() => run1.InflightEvents == 0);
			}
			var persisted = disk.RecordCount;
			abandoned.Should().Be(count - persisted, "only what never reached the spool is lost");

			// second run: nothing is written, and the backlog is exported
			var second = new InMemoryChannelSpool(disk);
			using var run2 = new SpoolChannel(SpoolChannel.Opts(second));
			await WaitUntil(() => disk.Pending == 0);
			(await run2.WaitForDrainAsync(Wait)).Should().BeTrue();

			disk.Ended.Select(e => SpoolChannel.IdOf(e.Record)).OrderBy(i => i).Should().Equal(Enumerable.Range(0, persisted), "each record that was in the spool ends once");
			run2.Calls.SelectMany(c => c.Ids).OrderBy(i => i).Should().Equal(Enumerable.Range(0, persisted));
			run2.Calls.Should().OnlyContain(c => !c.Hot, "after a restart the events are gone: the bytes are what is sent");
		}, iter: 12);
	}

	/// <summary>A process that starts, and at once asks for the drain, must still send what the last run left: the completion waits for the recovery.</summary>
	[Test]
	public async Task ADrainAskedForWhileTheSpoolRecoversStillExportsTheBacklog()
	{
		var disk = new InMemoryDisk();
		var stuck = new TaskCompletionSource<SpoolResponse>();
		using (var run1 = new SpoolChannel(SpoolChannel.Opts(new InMemoryChannelSpool(disk)), (_, ct) => stuck.Task.WaitAsync(ct)))
		{
			for (var i = 0; i < 6; i++)
				run1.TryWrite(new Item(i));
			await WaitUntil(() => disk.FrameCount >= 1);
			await WaitUntil(() => run1.InflightEvents == 0);
		}
		var persisted = disk.RecordCount;
		persisted.Should().BeGreaterThan(0);

		var gate = new TaskCompletionSource<bool>();
		using var run2 = new SpoolChannel(SpoolChannel.Opts(new InMemoryChannelSpool(disk) { RecoveryGate = gate.Task }));
		var drain = run2.WaitForDrainAsync(Wait).AsTask();
		await Task.Delay(50);
		drain.IsCompleted.Should().BeFalse("the backlog is not known yet");
		gate.SetResult(true);
		(await drain).Should().BeTrue();
		disk.Pending.Should().Be(0);
		run2.Calls.SelectMany(c => c.Ids).OrderBy(i => i).Should().Equal(Enumerable.Range(0, persisted));
	}

	[Test]
	public async Task ADisposedChannelFlushesAndClosesItsSpool()
	{
		var disk = new InMemoryDisk();
		var spool = new InMemoryChannelSpool(disk);
		var channel = new SpoolChannel(SpoolChannel.Opts(spool));
		channel.TryWrite(new Item(1));
		(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();
		channel.Dispose();
		spool.FlushCalled.Should().BeTrue();
		spool.Disposed.Should().BeTrue();
	}

	[Test]
	public async Task ABatchTheSpoolRefusesIsExportedFromMemoryAndNeverReachesTheSpool()
	{
		var disk = new InMemoryDisk();
		var spool = new InMemoryChannelSpool(disk) { Capacity = 0 };
		using var channel = new SpoolChannel(SpoolChannel.Opts(spool));
		for (var i = 0; i < 12; i++)
			channel.TryWrite(new Item(i));
		(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();
		channel.Calls.SelectMany(c => c.Ids).OrderBy(i => i).Should().Equal(Enumerable.Range(0, 12));
		spool.Appends.Should().Be(0);
		disk.Ended.Should().BeEmpty();
	}

	[Test]
	public async Task AnExportThatIsCutShortGivesTheLeaseBackAndDoesNotEndTheRecords()
	{
		var disk = new InMemoryDisk();
		var spool = new InMemoryChannelSpool(disk);
		var entered = new TaskCompletionSource<bool>();
		using var cancel = new CancellationTokenSource();
		var options = SpoolChannel.Opts(spool);
		options.CancellationToken = cancel.Token;
		using var channel = new SpoolChannel(options, async (_, ct) =>
		{
			entered.TrySetResult(true);
			await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
			return new SpoolResponse();
		});
		channel.TryWrite(new Item(7));
		await entered.Task.WaitAsync(Wait);
		await cancel.CancelAsync();
		await WaitUntil(() => spool.Releases == 1);
		disk.Ended.Should().BeEmpty("the record was not delivered, so it is not ended");
		disk.Pending.Should().Be(1);
	}

	[Test]
	public async Task AProbeLeaseMakesOneAttemptAndItsFailureIsReportedAsARequestFailure()
	{
		var disk = new InMemoryDisk();
		var spool = new InMemoryChannelSpool(disk) { LeasePolicy = n => n == 1 ? (true, 1) : (false, null) };
		var calls = 0;
		using var channel = new SpoolChannel(SpoolChannel.Opts(spool, maxRetries: 5), (_, _) =>
			Task.FromResult(new SpoolResponse { Failed = Interlocked.Increment(ref calls) == 1 }));
		channel.TryWrite(new Item(1));
		await WaitUntil(() => spool.Releases == 1);
		(await channel.WaitForDrainAsync(Wait)).Should().BeTrue();
		calls.Should().Be(2, "the probe made one attempt, whatever ExportMaxRetries says, and the lease that followed made one that worked");
		spool.Completions.Should().Be(1);
		disk.Ended.Select(e => e.Outcome).Should().Equal([RecordOutcome.Done], "the frame was leased again and delivered");
	}

	[Test]
	public async Task SelectKeepsTheRecordsAndTheirOrderWithoutCopyingBytes()
	{
		await (from n in Gen.Int[1, 30]
				from keep in Gen.Bool.Array[n]
				from size in Gen.Int[1, 9].Array[n]
				from split in Gen.Int[1, 7]
				select (n, keep, size, split)).SampleAsync(input =>
		{
			var (n, keep, size, split) = input;
			var records = Enumerable.Range(0, n).Select(i => Enumerable.Repeat((byte)(i % 250 + 1), size[i]).ToArray()).ToArray();
			var all = records.SelectMany(r => r).ToArray();
			var ends = new int[n];
			var at = 0;
			for (var i = 0; i < n; i++)
				ends[i] = at += records[i].Length;

			// the body in pieces of `split` bytes, the way a pipe hands out a frame
			var batch = new RecordBatch(Chunked(all, split), ends);
			var kept = batch.Select(keep);

			var expected = records.Where((_, i) => keep[i]).ToArray();
			kept.Count.Should().Be(expected.Length);
			SpoolChannel.Bytes(kept.Body).Should().Equal(expected.SelectMany(r => r).ToArray());
			for (var i = 0; i < expected.Length; i++)
				SpoolChannel.Bytes(kept.Record(i)).Should().Equal(expected[i]);
			if (kept.Count > 0)
				kept.Ends[^1].Should().Be((int)kept.Body.Length);
			return Task.CompletedTask;
		}, iter: 300);
	}

	[Test]
	public async Task SelectingEverythingOrNothingDoesNotAddOrLoseARecord()
	{
		var batch = new RecordBatch(new System.Buffers.ReadOnlySequence<byte>([1, 2, 3, 4]), [2, 4]);
		SpoolChannel.Bytes(batch.Select([true, true]).Body).Should().Equal(1, 2, 3, 4);
		batch.Select([false, false]).Count.Should().Be(0);
		SpoolChannel.Bytes(batch.Select([false, true]).Body).Should().Equal(3, 4);
		var wrong = () => batch.Select([true]);
		wrong.Should().Throw<ArgumentException>();
		await Task.CompletedTask;
	}

	private static System.Buffers.ReadOnlySequence<byte> Chunked(byte[] bytes, int size)
	{
		var pieces = new List<byte[]>();
		for (var i = 0; i < bytes.Length; i += size)
			pieces.Add(bytes.AsSpan(i, Math.Min(size, bytes.Length - i)).ToArray());
		if (pieces.Count == 1)
			return new System.Buffers.ReadOnlySequence<byte>(pieces[0]);
		Chunk? first = null, last = null;
		foreach (var piece in pieces)
		{
			var chunk = new Chunk(piece, last);
			first ??= chunk;
			last = chunk;
		}
		return new System.Buffers.ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
	}

	private sealed class Chunk : System.Buffers.ReadOnlySequenceSegment<byte>
	{
		public Chunk(byte[] bytes, Chunk? previous)
		{
			Memory = bytes;
			if (previous is null)
				return;
			RunningIndex = previous.RunningIndex + previous.Memory.Length;
			previous.Next = this;
		}
	}

	private static async Task WaitUntil(Func<bool> condition)
	{
		var until = DateTime.UtcNow + Wait;
		while (!condition())
		{
			if (DateTime.UtcNow > until)
				throw new TimeoutException("The condition did not hold in time.");
			await Task.Delay(5).ConfigureAwait(false);
		}
	}
}
