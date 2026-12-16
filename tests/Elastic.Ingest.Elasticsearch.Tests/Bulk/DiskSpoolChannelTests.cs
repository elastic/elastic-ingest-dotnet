// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Channels.DiskSpooling;
using Elastic.Channels.Spool;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>An Elasticsearch channel with the real disk spool, on a mock file system: what a user gets when they set <c>BufferOptions.Spool</c>.</summary>
public class DiskSpoolChannelTests
{
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

	private static DiskSpool Spool(MockFileSystem fs, Action<DiskSpoolOptions> configure = null)
	{
		var options = new DiskSpoolOptions
		{
			Directory = "/spool",
			FileSystem = fs,
			SegmentMaxBytes = 4096,
			MaxBytes = 128 * 1024,
			Durability = SpoolDurability.OsBuffered,
			CheckpointInterval = TimeSpan.Zero,
			CircuitBackoff = TimeSpan.FromMilliseconds(20),
			CircuitBackoffMax = TimeSpan.FromMilliseconds(100)
		};
		configure?.Invoke(options);
		return DiskSpool.Open(options);
	}

	private static IngestChannel<BulkWire.Doc> Channel(ScriptedTransport t, DiskSpool spool, int outbound = 5, int retries = 1, Action<IngestChannelOptions<BulkWire.Doc>> configure = null)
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
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(5),
				OutboundBufferMaxLifetime = TimeSpan.FromHours(1),
				Spool = spool
			}
		};
		configure?.Invoke(options);
		return new IngestChannel<BulkWire.Doc>(options);
	}

	private static BulkWire.Doc Doc(string payload) => new() { Timestamp = DateTimeOffset.UnixEpoch, Payload = payload };

	private static async Task Drain(IngestChannel<BulkWire.Doc> channel, DiskSpool spool = null) =>
		(await Task.Run(() => channel.WaitForDrainAsync(Wait).AsTask())).Should().BeTrue(spool is null ? "" : $"pending {spool.Statistics.PendingRecords}, appended {spool.RecordsAppended}, done {spool.Statistics.DoneRecords}, inflight {spool.InFlightFrames}, circuit {spool.Statistics.Circuit}, notdurable {spool.Statistics.NotDurableBatches}, failures {spool.Statistics.WriteFailures}, corrupt {spool.CorruptFrames}, rejected {spool.Statistics.RejectedRecords}, exhausted {spool.Statistics.ExhaustedRecords}");

	private static string[] Sent(ScriptedTransport t) => t.Requests.Select(r => Encoding.UTF8.GetString(r.Body)).ToArray();

	[Test]
	public async Task ABacklogIsSentWhereItWasWrittenForEvenWhenTheChannelIsConfiguredDifferentlyNow()
	{
		var fs = new MockFileSystem();
		using (var earlier = Spool(fs))
		{
			await earlier.RecoverAsync(CancellationToken.None);
			var body = Encoding.UTF8.GetBytes("{\"index\":{\"_index\":\"old-index\"}}\n{\"payload\":\"left behind\"}\n");
			await earlier.AppendAsync(
				new RecordBatch(new System.Buffers.ReadOnlySequence<byte>(body), [body.Length]) { Target = "old-index/_bulk?filter_path=errors,items.*.status" },
				CancellationToken.None
			);
		}

		var t = ScriptedTransport.AlwaysSucceeds();
		using var spool = Spool(fs);
		using (var channel = Channel(t, spool))
		{
			channel.TryWrite(Doc("new"));
			await Drain(channel, spool);
		}

		var requests = t.Requests.OrderBy(r => r.Path).ToArray();
		requests.Select(r => r.Path).Should().Equal("my-index/_bulk", "old-index/_bulk");
		Encoding.UTF8.GetString(requests[1].Body).Should().Contain("left behind");
	}

	[Test]
	public async Task ARejectedItemStillReachesServerRejectionCallbackWithItsEvent()
	{
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw("""{"errors":true,"items":[{"index":{"status":201}},{"index":{"status":400,"error":{"type":"mapper_parsing_exception","reason":"no"}}}]}"""));
		var rejected = new List<string>();
		using var spool = Spool(new MockFileSystem());
		using (var channel = Channel(t, spool, 2, configure: o => o.ServerRejectionCallback = items => { lock (rejected) rejected.AddRange(items.Select(i => i.Item1.Payload)); }))
		{
			channel.TryWrite(Doc("a"));
			channel.TryWrite(Doc("b"));
			await Drain(channel, spool);
		}
		rejected.Should().Equal("b");
		spool.Statistics.RejectedRecords.Should().Be(1);
	}

	[Test]
	public async Task ASpooledChannelSendsWhatAPlainChannelSendsAndLeavesNothingBehind()
	{
		var plain = ScriptedTransport.AlwaysSucceeds();
		using (var channel = Channel(plain, null))
		{
			for (var i = 0; i < 12; i++)
				channel.TryWrite(Doc($"event {i}"));
			await Drain(channel);
		}

		var fs = new MockFileSystem();
		var spooled = ScriptedTransport.AlwaysSucceeds();
		using var spool = Spool(fs);
		using (var channel = Channel(spooled, spool))
		{
			for (var i = 0; i < 12; i++)
				channel.TryWrite(Doc($"event {i}"));
			await Drain(channel, spool);
		}
		Sent(spooled).Should().Equal(Sent(plain));
		spool.Statistics.PendingRecords.Should().Be(0);
		spool.Statistics.DoneRecords.Should().Be(12);
		spool.RecordsAppended.Should().Be(12);
	}

	[Test]
	public async Task EventsWrittenWhileTheClusterWasDownAreSentAfterARestartOfTheProcess()
	{
		var fs = new MockFileSystem();
		var down = new ScriptedTransport((_, _) => ScriptedResponse.Http(503));
		using (var spool = Spool(fs))
		{
			using var channel = Channel(down, spool, outbound: 4, retries: 100000);
			for (var i = 0; i < 8; i++)
				channel.TryWrite(Doc($"survivor {i}"));
			var until = DateTime.UtcNow + Wait;
			while (spool.RecordsAppended < 8 && DateTime.UtcNow < until)
				await Task.Delay(5);
			spool.RecordsAppended.Should().Be(8);
		}

		var up = ScriptedTransport.AlwaysSucceeds();
		using var restarted = Spool(fs);
		restarted.Statistics.RecoveredRecords.Should().Be(8);
		using (var channel = Channel(up, restarted, outbound: 4))
			await Drain(channel, restarted);
		var all = string.Concat(Sent(up));
		for (var i = 0; i < 8; i++)
			all.Should().Contain($"survivor {i}");
		restarted.Statistics.PendingRecords.Should().Be(0);
	}

	[Test]
	public async Task AnOutageThatOutlastsTheRetriesLosesNothingAndTheCircuitOpensAndCloses()
	{
		var fs = new MockFileSystem();
		var calls = 0;
		// down for the first requests, then the cluster is back
		var t = new ScriptedTransport((_, _) => Interlocked.Increment(ref calls) <= 6 ? ScriptedResponse.Http(503) : ScriptedResponse.Items(201, 201, 201));
		// the circuit is seen by sampling it, so it stays open for much longer than the sampling period: a short backoff could pass between two samples
		using var spool = Spool(fs, o =>
		{
			o.CircuitBackoff = TimeSpan.FromMilliseconds(400);
			o.CircuitBackoffMax = TimeSpan.FromMilliseconds(400);
		});
		var opened = false;
		using (var channel = Channel(t, spool, outbound: 3, retries: 1))
		{
			for (var i = 0; i < 9; i++)
				channel.TryWrite(Doc($"keep {i}"));
			var until = DateTime.UtcNow + Wait;
			while (spool.Statistics.DoneRecords < 9 && DateTime.UtcNow < until)
			{
				opened |= spool.Statistics.Circuit != CircuitState.Closed;
				await Task.Delay(5);
			}
			await Drain(channel, spool);
		}
		var st = spool.Statistics;
		st.DoneRecords.Should().Be(9, $"an outage is not a loss; calls {calls}, circuit {st.Circuit}, pending {st.PendingRecords}, exhausted {st.ExhaustedRecords}, write failures {st.WriteFailures}");
		spool.Statistics.ExhaustedRecords.Should().Be(0, "a failed request does not end a record");
		spool.DroppedRecords.Should().Be(0);
		opened.Should().BeTrue("repeated whole-request failures open the circuit");
		var all = string.Concat(Sent(t));
		for (var i = 0; i < 9; i++)
			all.Should().Contain($"keep {i}");
	}

	[Test]
	public async Task ARecordTheServerRefusesIsADeadLetterWithItsErrorAndTheRestIsDelivered()
	{
		var fs = new MockFileSystem();
		var t = new ScriptedTransport((_, _) => ScriptedResponse.Raw("""{"errors":true,"items":[{"index":{"status":201}},{"index":{"status":400,"error":{"type":"mapper_parsing_exception","reason":"no"}}}]}"""));
		using var spool = Spool(fs);
		IReadOnlyList<DeadLetter> letters;
		using (var channel = Channel(t, spool, outbound: 2))
		{
			channel.TryWrite(Doc("fine"));
			channel.TryWrite(Doc("refused"));
			await Drain(channel);
			// the channel owns the spool and closes it when it is disposed: the letters are read while it runs
			letters = await spool.DeadLetters.ReadAsync(10, CancellationToken.None);
		}
		spool.Statistics.DoneRecords.Should().Be(1);
		spool.Statistics.RejectedRecords.Should().Be(1);
		var st = spool.Statistics;
		var letter = letters.Should().ContainSingle($"dead lettered {st.DeadLetteredRecords}, write failures {st.WriteFailures}").Subject;
		letter.Status.Should().Be(400);
		Encoding.UTF8.GetString(letter.Error.Span).Should().Contain("mapper_parsing_exception");
		Encoding.UTF8.GetString(letter.Record.Span).Should().Contain("refused");
	}

	[Test]
	public async Task ALetterThatIsReplayedIsSentAgain()
	{
		var fs = new MockFileSystem();
		var first = true;
		var t = new ScriptedTransport((_, _) => first
			? ScriptedResponse.Raw("""{"errors":true,"items":[{"index":{"status":400,"error":{"type":"x","reason":"no"}}}]}""")
			: ScriptedResponse.Items(201));
		using var spool = Spool(fs);
		using var channel = Channel(t, spool, outbound: 1);
		channel.TryWrite(Doc("fix me"));
		var seen = DateTime.UtcNow + Wait;
		while (spool.Statistics.DeadLetteredRecords < 1 && DateTime.UtcNow < seen)
			await Task.Delay(5);
		first = false;
		(await spool.DeadLetters.ReplayAsync(10, _ => true, CancellationToken.None)).Should().Be(1);
		var until = DateTime.UtcNow + Wait;
		while (t.Requests.Count < 2 && DateTime.UtcNow < until)
			await Task.Delay(5);
		t.Requests.Should().HaveCount(2);
		Encoding.UTF8.GetString(t.Requests[1].Body).Should().Contain("fix me");
		spool.DeadLetters.Count.Should().Be(0);
	}
}
