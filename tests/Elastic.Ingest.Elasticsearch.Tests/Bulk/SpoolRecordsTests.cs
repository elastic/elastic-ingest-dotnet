// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels;
using Elastic.Channels.Spool;
using Elastic.Channels.Tests.Spool;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// The records of an Elasticsearch channel: the bytes a spool keeps are the bytes that go on the wire, a retry sends a subset of them
/// without joining them, and what a bulk response says about a record is what the channel says about an event.
/// </summary>
public class SpoolRecordsTests
{
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

	private static IngestChannel<BulkWire.Doc> Channel(ScriptedTransport t, InMemoryChannelSpool spool, int outbound, int retries = 0, long? maxBytes = null, Action<IngestChannelOptions<BulkWire.Doc>> configure = null)
	{
		var options = new IngestChannelOptions<BulkWire.Doc>(t.Transport, TestSetup.IndexContext<BulkWire.Doc>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			DisableDiagnostics = true,
			BufferOptions = new BufferOptions
			{
				InboundBufferMaxSize = 1000,
				OutboundBufferMaxSize = outbound,
				ExportMaxConcurrency = 1,
				ExportMaxRetries = retries,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
				OutboundBufferMaxLifetime = TimeSpan.FromHours(1),
				OutboundBufferMaxBytes = maxBytes,
				Spool = spool
			}
		};
		configure?.Invoke(options);
		return new IngestChannel<BulkWire.Doc>(options);
	}

	private static BulkWire.Doc Doc(string payload) => new() { Timestamp = DateTimeOffset.UnixEpoch, Payload = payload };

	private static readonly Gen<List<string>> Payloads =
		Gen.OneOf("\n", "\r\n", "\"", "\\", "\u2028", "é", "日本語", "\t", "{\"a\":1}", "x", "yy", "zzz")
			.List[0, 6].Select(p => string.Concat(p)).List[1, 20];

	private static async Task Drain(IngestChannel<BulkWire.Doc> channel) =>
		(await Task.Run(() => channel.WaitForDrainAsync(Wait).AsTask())).Should().BeTrue();

	/// <summary>P7: the request a spooled channel sends is the request the same channel sends without a spool, byte for byte.</summary>
	[Test]
	public async Task TheRecordPathSendsTheBytesOfTheEventPath()
	{
		await Payloads.SampleAsync(async list =>
		{
			var plain = ScriptedTransport.AlwaysSucceeds();
			using (var channel = Channel(plain, null, list.Count))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				await Drain(channel);
			}

			var spooled = ScriptedTransport.AlwaysSucceeds();
			var disk = new InMemoryDisk();
			using (var channel = Channel(spooled, new InMemoryChannelSpool(disk), list.Count))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				await Drain(channel);
			}

			spooled.Requests.Select(r => r.Body).Should().BeEquivalentTo(plain.Requests.Select(r => r.Body), o => o.WithStrictOrdering());
			spooled.Requests.Select(r => r.PathAndQuery).Should().Equal(plain.Requests.Select(r => r.PathAndQuery));
			disk.Ended.Should().HaveCount(list.Count);
			disk.Ended.Should().OnlyContain(e => e.Outcome == RecordOutcome.Done);
			disk.Pending.Should().Be(0);
		}, iter: 60);
	}

	/// <summary>A retry sends the records the server asked for again, as they were written, and the others are done.</summary>
	[Test]
	public async Task ARetrySendsTheRecordsTheServerAskedForAsTheyWereWritten()
	{
		await (from list in Payloads
				from retry in Gen.Bool.Array[list.Count]
				select (list, retry)).SampleAsync(async input =>
		{
			var (list, retry) = input;
			var t = new ScriptedTransport((attempt, request) => attempt == 0
				? ScriptedResponse.Items(retry.Select(r => r ? 429 : 201).ToArray())
				: ScriptedResponse.Items(Enumerable.Repeat(201, ScriptedTransport.CountOperations(request)).ToArray()));
			var disk = new InMemoryDisk();
			using (var channel = Channel(t, new InMemoryChannelSpool(disk), list.Count, retries: 2))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				await Drain(channel);
			}

			var first = t.Requests[0].Lines;
			var expected = Enumerable.Range(0, list.Count).Where(i => retry[i]).SelectMany(i => new[] { first[i * 2], first[(i * 2) + 1] }).ToArray();
			if (retry.Any(r => r))
			{
				t.Requests.Should().HaveCount(2);
				t.Requests[1].Lines.Should().Equal(expected, "the retry is the same lines, not serialized again");
			}
			else
				t.Requests.Should().HaveCount(1);
			disk.Ended.Should().HaveCount(list.Count);
			disk.Ended.Should().OnlyContain(e => e.Outcome == RecordOutcome.Done);
		}, iter: 50);
	}

	[Test]
	public async Task ARejectedItemIsDeadLetteredWithItsStatusAndError()
	{
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw("""{"errors":true,"items":[{"index":{"status":201}},{"index":{"status":400,"error":{"type":"mapper_parsing_exception","reason":"no"}}}]}"""));
		var disk = new InMemoryDisk();
		var rejected = 0;
		using (var channel = Channel(t, new InMemoryChannelSpool(disk), 2, configure: o => o.ServerRejectionCallback = r => rejected += r.Count))
		{
			channel.TryWrite(Doc("a"));
			channel.TryWrite(Doc("b"));
			await Drain(channel);
		}
		disk.Ended.Select(e => e.Outcome).Should().Equal(RecordOutcome.Done, RecordOutcome.Reject);
		var letter = disk.DeadLetters.Should().ContainSingle().Subject;
		letter.Result.Status.Should().Be(400);
		using var error = JsonDocument.Parse(letter.Result.Error);
		error.RootElement.GetProperty("type").GetString().Should().Be("mapper_parsing_exception");
		error.RootElement.GetProperty("reason").GetString().Should().Be("no");
		Encoding.UTF8.GetString(letter.Record).Should().Contain("\"b\"");
		rejected.Should().Be(1, "a hot batch still tells ServerRejectionCallback");
	}

	[Test]
	public async Task ARequestThatFailedAsAWholeNeverEndsItsRecordsUnlessItCanNeverBeAccepted()
	{
		foreach (var (status, rejects) in new[] { (503, false), (429, false), (401, false), (500, false), (400, true), (413, true) })
		{
			var t = new ScriptedTransport((_, _) => ScriptedResponse.Http(status));
			var disk = new InMemoryDisk();
			using (var channel = Channel(t, new InMemoryChannelSpool(disk), 2, retries: 1))
			{
				channel.TryWrite(Doc("a"));
				channel.TryWrite(Doc("b"));
				if (rejects)
					await Drain(channel);
				else
				{
					// the destination is down: the batch is tried again and again, and never ends
					var until = DateTime.UtcNow + Wait;
					while (t.Requests.Count < 4 && DateTime.UtcNow < until)
						await Task.Delay(5);
					t.Requests.Count.Should().BeGreaterThanOrEqualTo(4, $"a {status} is tried again");
					disk.Ended.Should().BeEmpty($"a {status} says nothing about the records");
					disk.Pending.Should().Be(1);
				}
			}
			if (rejects)
			{
				t.Requests.Should().HaveCount(1, $"a {status} is final");
				disk.Ended.Select(e => e.Outcome).Should().OnlyContain(o => o == RecordOutcome.Reject);
				disk.Ended.Should().HaveCount(2);
			}
		}
	}

	/// <summary>The byte budget cuts a batch between records, at the places it cuts a batch of events.</summary>
	[Test]
	public async Task TheByteBudgetCutsBetweenRecordsWhereTheEventPathCuts()
	{
		await (from list in Payloads
				from budget in Gen.Int[60, 400]
				select (list, budget)).SampleAsync(async input =>
		{
			var (list, budget) = input;
			var plain = ScriptedTransport.AlwaysSucceeds();
			using (var channel = Channel(plain, null, list.Count, maxBytes: budget))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				await Drain(channel);
			}
			var spooled = ScriptedTransport.AlwaysSucceeds();
			var disk = new InMemoryDisk();
			using (var channel = Channel(spooled, new InMemoryChannelSpool(disk), list.Count, maxBytes: budget))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				await Drain(channel);
			}
			spooled.Requests.Select(r => r.Body).Should().BeEquivalentTo(plain.Requests.Select(r => r.Body), o => o.WithStrictOrdering());
			disk.Ended.Should().HaveCount(list.Count);
		}, iter: 40);
	}

	[Test]
	public async Task ABacklogFromAnEarlierRunIsSentAsItWasWritten()
	{
		await Payloads.SampleAsync(async list =>
		{
			var disk = new InMemoryDisk();
			var down = new ScriptedTransport((_, _) => ScriptedResponse.Http(503));
			var first = new InMemoryChannelSpool(disk);
			using (var channel = Channel(down, first, list.Count, retries: 100000, configure: o => o.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(20)))
			{
				foreach (var p in list)
					channel.TryWrite(Doc(p));
				while (disk.RecordCount < list.Count || down.Requests.Count == 0)
					await Task.Delay(5);
			}
			var written = down.Requests[0].Body;

			var up = ScriptedTransport.AlwaysSucceeds();
			using (var channel = Channel(up, new InMemoryChannelSpool(disk), list.Count))
				while (disk.Pending > 0)
					await Task.Delay(5);
			up.Requests.Should().ContainSingle().Which.Body.Should().Equal(written, "what was written is what is sent after a restart");
		}, iter: 15);
	}

	[Test]
	public async Task ACustomEventWriterAndASpoolDoNotGoTogether()
	{
		var t = ScriptedTransport.AlwaysSucceeds();
		var create = () => Channel(t, new InMemoryChannelSpool(new InMemoryDisk()), 5, configure: o =>
			o.EventWriter = new StreamingWriter());
		create.Should().Throw<InvalidOperationException>().WithMessage("*does not support records*");
		await Task.CompletedTask;
	}

	private sealed class StreamingWriter : IElasticsearchEventWriter<BulkWire.Doc>
	{
		public System.Action<System.Buffers.ArrayBufferWriter<byte>, BulkWire.Doc> WriteToArrayBuffer { get; set; }

		public System.Func<System.IO.Stream, BulkWire.Doc, System.Threading.CancellationToken, Task> WriteToStreamAsync { get; set; } = (_, _, _) => Task.CompletedTask;
	}
}
