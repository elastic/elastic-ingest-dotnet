// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

public class DiskSpoolMetricsTests
{
	// the listener sees every spool of the process, tests run side by side: each test has a directory of its own
	private static string Unique() => "/spool-" + Guid.NewGuid().ToString("N");

	private sealed class Collector : IDisposable
	{
		private readonly MeterListener _listener = new();
		private readonly string _directory;
		public List<(string Name, long Value, string? Outcome)> Last { get; } = [];

		public Collector(string directory)
		{
			_directory = directory;
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Meter.Name == DiskSpool.MeterName)
					listener.EnableMeasurementEvents(instrument);
			};
			_listener.SetMeasurementEventCallback<long>(Record);
			_listener.SetMeasurementEventCallback<int>((i, v, t, s) => Record(i, v, t, s));
			_listener.Start();
		}

		private void Record(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
		{
			string? outcome = null;
			var directory = "";
			foreach (var tag in tags)
			{
				if (tag.Key == "outcome")
					outcome = tag.Value as string;
				if (tag.Key == "elastic.spool.directory")
					directory = tag.Value as string ?? "";
			}
			if (directory == _directory)
				Last.Add((instrument.Name, value, outcome));
		}

		public long Read(string name, string? outcome = null)
		{
			Last.Clear();
			_listener.RecordObservableInstruments();
			return Last.Single(m => m.Name == name && m.Outcome == outcome).Value;
		}

		public void Dispose() => _listener.Dispose();
	}

	[Test]
	public async Task TheInstrumentsReadTheStatisticsOfTheSpool()
	{
		var (h, dir) = (new SpoolHarness(), Unique());
		using var spool = await h.StartAsync(o => o.Directory = dir);
		using var metrics = new Collector(dir);
		await spool.AppendAsync(SpoolHarness.Batch("a", "b", "c", "d", "e", "f"), CancellationToken.None);
		await spool.AppendAsync(SpoolHarness.Batch("g"), CancellationToken.None);

		metrics.Read("elastic.channels.spool.records.appended").Should().Be(7);
		metrics.Read("elastic.channels.spool.records.pending").Should().Be(7);
		metrics.Read("elastic.channels.spool.segments").Should().Be(1);
		metrics.Read("elastic.channels.spool.bytes").Should().BeGreaterThan(0);

		var lease = (await spool.LeaseAsync(CancellationToken.None))!;
		spool.Complete(lease, [RecordResult.Done, RecordResult.Done, RecordResult.Done, RecordResult.Reject(400), new RecordResult(RecordOutcome.Exhausted), new RecordResult(RecordOutcome.Exhausted)], false);
		lease.Batch.Dispose();

		metrics.Read("elastic.channels.spool.records.ended", "done").Should().Be(3);
		metrics.Read("elastic.channels.spool.records.ended", "rejected").Should().Be(1);
		metrics.Read("elastic.channels.spool.records.ended", "exhausted").Should().Be(2);
		metrics.Read("elastic.channels.spool.records.dead_lettered").Should().Be(3);
		metrics.Read("elastic.channels.spool.records.pending").Should().Be(1);
		metrics.Read("elastic.channels.spool.circuit.state").Should().Be(0);
	}

	[Test]
	public async Task TheDeadLetterQueueDoesNotPublishAMeterOfItsOwn()
	{
		var (h, dir) = (new SpoolHarness(), Unique());
		using var spool = await h.StartAsync(o => o.Directory = dir);
		using var metrics = new Collector(dir + "/dlq");

		var read = () => metrics.Read("elastic.channels.spool.bytes");

		read.Should().Throw<InvalidOperationException>("nothing was published for the directory of the queue");
	}

	[Test]
	public async Task DisposingTheSpoolEndsItsMeter()
	{
		var (h, dir) = (new SpoolHarness(), Unique());
		var spool = await h.StartAsync(o => o.Directory = dir);
		using var metrics = new Collector(dir);
		metrics.Read("elastic.channels.spool.segments").Should().Be(0);

		spool.Dispose();

		var read = () => metrics.Read("elastic.channels.spool.segments");
		read.Should().Throw<InvalidOperationException>();
	}
}
