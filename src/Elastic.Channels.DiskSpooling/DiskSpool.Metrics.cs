// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Elastic.Channels.DiskSpooling;

public sealed partial class DiskSpool
{
	/// <summary>The name of the <see cref="Meter"/> of a spool, for <c>AddMeter</c>.</summary>
	public const string MeterName = "Elastic.Channels.DiskSpooling";

	/// <summary>
	/// The meter of the spool. Every instrument is observed: nothing is counted on the hot path, the numbers are read from the statistics of the spool when
	/// a listener collects. Each measurement carries the <c>elastic.spool.directory</c> tag.
	/// </summary>
	private Meter CreateMeter()
	{
		var meter = new Meter(MeterName, typeof(DiskSpool).Assembly.GetName().Version?.ToString());
		var directory = new KeyValuePair<string, object?>("elastic.spool.directory", _options.Directory);

		Measurement<long> Measure(long value, string? outcome = null) =>
			outcome is null
				? new Measurement<long>(value, directory)
				: new Measurement<long>(value, directory, new KeyValuePair<string, object?>("outcome", outcome));

		_ = meter.CreateObservableUpDownCounter(
			"elastic.channels.spool.bytes",
			() => Measure(Statistics.BytesOnDisk),
			"By",
			"What the directory of the spool takes on disk, the dead letter queue included"
		);
		_ = meter.CreateObservableUpDownCounter(
			"elastic.channels.spool.hot.bytes",
			() => Measure(Statistics.HotBytes),
			"By",
			"Memory held for batches that were appended and not leased yet, exported without a read from disk"
		);
		_ = meter.CreateObservableUpDownCounter("elastic.channels.spool.segments", () => Measure(Statistics.Segments), "{segment}", "Segment files on disk");
		_ = meter.CreateObservableUpDownCounter(
			"elastic.channels.spool.records.pending",
			() => Measure(Statistics.PendingRecords),
			"{record}",
			"Records on disk that have not reached an end"
		);
		_ = meter.CreateObservableUpDownCounter(
			"elastic.channels.spool.budget.units",
			() => Measure(Statistics.BudgetUnits),
			"{segment}",
			"Units of the shared budget the spool holds"
		);
		_ = meter.CreateObservableGauge(
			"elastic.channels.spool.circuit.state",
			() => new Measurement<int>((int)Statistics.Circuit, directory),
			"{state}",
			"The reader circuit: 0 closed, 1 open, 2 half open"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.records.appended",
			() => Measure(Statistics.AppendedRecords),
			"{record}",
			"Records written to disk"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.records.ended",
			() =>
			{
				var s = Statistics;
				return new[]
				{
					Measure(s.DoneRecords, "done"),
					Measure(s.RejectedRecords, "rejected"),
					Measure(s.ExhaustedRecords, "exhausted"),
					Measure(s.ExpiredRecords, "expired"),
					Measure(s.EvictedRecords, "evicted")
				};
			},
			"{record}",
			"Records that left the spool, by how they ended"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.records.not_durable",
			() => Measure(Statistics.NotDurableRecords),
			"{record}",
			"Records that did not get on disk because the spool was full or a write failed"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.records.dead_lettered",
			() => Measure(Statistics.DeadLetteredRecords),
			"{record}",
			"Records kept in the dead letter queue"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.batches.corrupt",
			() => Measure(Statistics.CorruptBatches),
			"{batch}",
			"Batches that failed their checksum and were skipped"
		);
		_ = meter.CreateObservableCounter(
			"elastic.channels.spool.write.failures",
			() => Measure(Statistics.WriteFailures),
			"{failure}",
			"Writes and deletes that failed with an error of the disk"
		);
		return meter;
	}
}
