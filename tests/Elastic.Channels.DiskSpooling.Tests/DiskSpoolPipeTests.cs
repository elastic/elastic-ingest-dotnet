// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>Bytes go in from a pipe and come out as one, with records cut at the right places and batches ended only when the consumer advanced past them.</summary>
public class DiskSpoolPipeTests
{
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

	private sealed class Segment : ReadOnlySequenceSegment<byte>
	{
		public Segment(ReadOnlyMemory<byte> memory, long running)
		{
			Memory = memory;
			RunningIndex = running;
		}

		public Segment Add(ReadOnlyMemory<byte> memory)
		{
			var next = new Segment(memory, RunningIndex + Memory.Length);
			Next = next;
			return next;
		}
	}

	private static ReadOnlySequence<byte> Cut(byte[] bytes, int[] cuts)
	{
		var points = cuts.Select(c => c % (bytes.Length + 1)).Append(0).Append(bytes.Length).Distinct().OrderBy(c => c).ToArray();
		Segment? first = null, last = null;
		for (var i = 0; i < points.Length - 1; i++)
		{
			var memory = bytes.AsMemory(points[i], points[i + 1] - points[i]);
			last = last is null ? first = new Segment(memory, 0) : last.Add(memory);
		}
		return first is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(first, 0, last!, last!.Memory.Length);
	}

	private static string Op(string action, string body) => action == "delete" ? $"{{\"{action}\":{{\"_id\":\"{body}\"}}}}\n" : $"{{\"{action}\":{{\"_id\":\"{body}\"}}}}\n{{\"f\":\"{body}\"}}\n";

	private static readonly Gen<string> Operation = Gen.Select(Gen.OneOf("index", "create", "update", "delete"), Gen.Char.AlphaNumeric.Array[1, 12].Select(c => new string(c)), Op);

	private static List<string> Split(RecordSplitter splitter, byte[] bytes, int[] cuts)
	{
		var buffer = Cut(bytes, cuts);
		var all = new List<string>();
		while (splitter(in buffer, out var length))
		{
			all.Add(Encoding.UTF8.GetString(buffer.Slice(0, length).ToArray()));
			buffer = buffer.Slice(length);
		}
		buffer.IsEmpty.Should().BeTrue();
		return all;
	}

	[Test]
	public void BulkOperationsAreSplitWhereverTheBytesWereCut()
	{
		Gen.Select(Operation.List[1, 20], Gen.Int[0, 1000].Array[0, 8]).Sample((ops, cuts) =>
		{
			var bytes = Encoding.UTF8.GetBytes(string.Concat(ops));
			return Split(RecordSplitters.BulkOperations, bytes, cuts).SequenceEqual(ops);
		}, iter: 300);
	}

	[Test]
	public void LinesAreSplitWhereverTheBytesWereCut()
	{
		Gen.Select(Gen.Char.AlphaNumeric.Array[0, 20].Select(c => new string(c)).List[1, 15], Gen.Int[0, 1000].Array[0, 8]).Sample((lines, cuts) =>
		{
			var expected = lines.Select(l => l + "\n").ToList();
			var bytes = Encoding.UTF8.GetBytes(string.Concat(expected));
			return Split(RecordSplitters.Lines, bytes, cuts).SequenceEqual(expected);
		}, iter: 300);
	}

	[Test]
	public void AnIncompleteOperationNeedsMoreBytesAtEveryCut()
	{
		Gen.Select(Operation, Gen.Int[0, 1000]).Sample((op, cut) =>
		{
			var bytes = Encoding.UTF8.GetBytes(op);
			var at = cut % (bytes.Length - 1); // never the whole operation
			var buffer = new ReadOnlySequence<byte>(bytes, 0, at);
			return !RecordSplitters.BulkOperations(in buffer, out _);
		}, iter: 300);
	}

	[Test]
	public void AnActionThatIsNotOneOfTheFourIsAnError()
	{
		var buffer = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("{\"remove\":{}}\n{}\n"));
		var act = () => RecordSplitters.BulkOperations(in buffer, out _);
		act.Should().Throw<InvalidDataException>();
	}

	private static async Task<(PipeReader Reader, Task Feed)> FeedAsync(byte[] bytes, int chunk, bool complete = true)
	{
		var pipe = new Pipe();
		var feed = Task.Run(async () =>
		{
			for (var i = 0; i < bytes.Length; i += chunk)
			{
				var n = Math.Min(chunk, bytes.Length - i);
				await pipe.Writer.WriteAsync(bytes.AsMemory(i, n));
			}
			if (complete)
				await pipe.Writer.CompleteAsync();
		});
		await Task.Yield();
		return (pipe.Reader, feed);
	}

	[Test]
	public async Task BytesFromAPipeBecomeRecordsInTheSpoolInTheOrderTheyCame()
	{
		var ops = Enumerable.Range(0, 25).Select(i => Op(i % 4 == 3 ? "delete" : "index", $"id{i}")).ToArray();
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		var (reader, feed) = await FeedAsync(Encoding.UTF8.GetBytes(string.Concat(ops)), 7);

		var result = await spool.AppendFromAsync(reader, RecordSplitters.BulkOperations, new PipeAppendOptions { BatchMaxRecords = 4, Target = "logs/_bulk" });
		await feed;

		result.Records.Should().Be(25);
		result.NotDurableRecords.Should().Be(0);
		(await SpoolHarness.DrainAsync(spool)).Should().Equal(ops);
	}

	[Test]
	public async Task BytesThatEndInTheMiddleOfARecordAreAnError()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		var (reader, _) = await FeedAsync(Encoding.UTF8.GetBytes("{\"index\":{}}\n{\"a\":1}\n{\"index\":{}}\n"), 100);

		var act = async () => await spool.AppendFromAsync(reader, RecordSplitters.BulkOperations);

		await act.Should().ThrowAsync<InvalidDataException>();
	}

	[Test]
	public async Task ARecordLongerThanTheLimitIsAnErrorBeforeItIsBufferedWithoutEnd()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		var (reader, _) = await FeedAsync(Encoding.UTF8.GetBytes(new string('x', 5000)), 1000, complete: false);

		var act = async () => await spool.AppendFromAsync(reader, RecordSplitters.Lines, new PipeAppendOptions { MaxRecordBytes = 2000 });

		await act.Should().ThrowAsync<InvalidDataException>();
	}

	[Test]
	public async Task ASpoolThatRefusesABatchEndsTheCallAndCountsItAsNotDurable()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o =>
		{
			o.FullMode = SpoolFullMode.DropNewest;
			o.SegmentMaxBytes = 1024;
			o.MaxBytes = 16 * 1024;
		});
		var line = new string('l', 200) + "\n";
		var (reader, _) = await FeedAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, 200))), 4096);

		var result = await spool.AppendFromAsync(reader, RecordSplitters.Lines, new PipeAppendOptions { BatchMaxRecords = 5 });

		result.NotDurableRecords.Should().Be(5);
		result.Records.Should().BeGreaterThan(0).And.BeLessThan(200);
		spool.Statistics.PendingRecords.Should().Be(result.Records);
	}

	private static async Task<byte[]> ReadAllAsync(SpoolPipeReader reader, Func<int>? onBatch = null)
	{
		var all = new List<byte>();
		using var cts = new CancellationTokenSource(Wait);
		while (true)
		{
			var read = await reader.ReadAsync(cts.Token);
			all.AddRange(read.Buffer.ToArray());
			reader.AdvanceTo(read.Buffer.End);
			if (read.IsCompleted)
				return all.ToArray();
		}
	}

	[Test]
	public async Task TheReaderIsTheBatchesAsOneStreamAndTheyEndWhenTheConsumerAdvancedPastThem()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("one\n", "two\n"), CancellationToken.None);
		await spool.AppendAsync(SpoolHarness.Batch("three\n"), CancellationToken.None);
		var reader = spool.CreateReader();

		var read = await reader.ReadAsync();

		Encoding.UTF8.GetString(read.Buffer.ToArray()).Should().Be("one\ntwo\nthree\n");
		reader.HeldBatches.Should().Be(2);
		spool.Statistics.DoneRecords.Should().Be(0);

		// the first batch is 8 bytes: advancing 3 bytes into it ends nothing, advancing 8 ends it
		reader.AdvanceTo(read.Buffer.GetPosition(3));
		spool.Statistics.DoneRecords.Should().Be(0);
		read = await reader.ReadAsync();
		reader.AdvanceTo(read.Buffer.GetPosition(5));
		spool.Statistics.DoneRecords.Should().Be(2);
		reader.HeldBatches.Should().Be(1);

		read = await reader.ReadAsync();
		Encoding.UTF8.GetString(read.Buffer.ToArray()).Should().Be("three\n");
		reader.AdvanceTo(read.Buffer.End);
		spool.Statistics.DoneRecords.Should().Be(3);
		spool.CompleteAdding();
		read = await reader.ReadAsync();
		read.IsCompleted.Should().BeTrue();
		read.Buffer.IsEmpty.Should().BeTrue();
		spool.Statistics.PendingRecords.Should().Be(0);
		reader.Complete();
	}

	[Test]
	public async Task ABatchThatWasOnlyPartlyReadIsGivenBackAndReadAgainWhenTheReaderIsCompleted()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		await spool.AppendAsync(SpoolHarness.Batch("abcdef"), CancellationToken.None);
		var reader = spool.CreateReader();
		var read = await reader.ReadAsync();
		reader.AdvanceTo(read.Buffer.GetPosition(3), read.Buffer.End);

		reader.Complete();

		spool.Statistics.PendingRecords.Should().Be(1);
		spool.Statistics.DoneRecords.Should().Be(0);
		(await SpoolHarness.DrainAsync(spool)).Should().Equal("abcdef");
	}

	[Test]
	public async Task AReadWaitsForABatchAndCancelPendingReadEndsTheWait()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync();
		var reader = spool.CreateReader();

		var waiting = reader.ReadAsync().AsTask();
		await Task.Delay(50);
		waiting.IsCompleted.Should().BeFalse();
		reader.CancelPendingRead();
		var canceled = await waiting.WaitAsync(Wait);
		canceled.IsCanceled.Should().BeTrue();
		reader.AdvanceTo(canceled.Buffer.End);

		var next = reader.ReadAsync().AsTask();
		await spool.AppendAsync(SpoolHarness.Batch("later"), CancellationToken.None);
		var read = await next.WaitAsync(Wait);
		Encoding.UTF8.GetString(read.Buffer.ToArray()).Should().Be("later");
		reader.AdvanceTo(read.Buffer.End);
		reader.Complete();
	}

	[Test]
	public async Task AConsumerThatFailedCountsForTheCircuitOfTheSpool()
	{
		var h = new SpoolHarness();
		using var spool = await h.StartAsync(o => o.CircuitThreshold = 1);
		await spool.AppendAsync(SpoolHarness.Batch("a"), CancellationToken.None);
		var reader = spool.CreateReader();
		var read = await reader.ReadAsync();
		reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);

		reader.Complete(new IOException("the connection broke"));

		spool.Statistics.Circuit.Should().NotBe(CircuitState.Closed);
	}

	[Test]
	public async Task AProxyFromOnePipeToAnotherLosesNothingAndLeavesNothingBehind()
	{
		await Gen.Select(Operation.List[1, 40], Gen.Int[1, 64], Gen.Int[1, 10]).SampleAsync(async (ops, chunk, batch) =>
		{
			var h = new SpoolHarness();
			using var spool = await h.StartAsync(o => o.FullMode = SpoolFullMode.Wait);
			var input = Encoding.UTF8.GetBytes(string.Concat(ops));
			var (source, feed) = await FeedAsync(input, chunk);
			var reader = spool.CreateReader();
			var drain = Task.Run(() => ReadAllAsync(reader));

			var result = await spool.AppendFromAsync(source, RecordSplitters.BulkOperations, new PipeAppendOptions { BatchMaxRecords = batch });
			spool.CompleteAdding();
			var output = await drain.WaitAsync(Wait);
			await feed;
			reader.Complete();

			result.Records.Should().Be(ops.Count);
			output.Should().Equal(input);
			spool.Statistics.PendingRecords.Should().Be(0);
			return true;
		}, iter: 40);
	}
}
