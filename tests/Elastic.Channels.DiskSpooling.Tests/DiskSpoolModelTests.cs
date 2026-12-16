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

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>
/// The spool against a model of what it promises, over generated operations and crashes. The model is a list of batches, each ended or not.
/// After a restart the spool has to hand out exactly the batches from the first one that did not end, in the order they were written:
/// that is at-least-once (nothing that did not end is lost, P1), in order (P2), with no batch before the commit cursor sent again,
/// and the directory never takes more than <c>MaxBytes</c> (P3) at any step.
/// </summary>
public class DiskSpoolModelTests
{
	private abstract record Op;

	private sealed record Append(string[] Records) : Op;

	private sealed record Finish(bool Reject) : Op;

	private sealed record GiveBack : Op;

	private sealed record Restart(Crash How) : Op;

	private enum Crash { Dispose, Process, Machine }

	private static readonly Gen<string> Record =
		Gen.Char.AlphaNumeric.Array[3, 70].Select(c => new string(c));

	private static readonly Gen<Op> Ops = Gen.Frequency(
		(5, Record.List[1, 3].Select(l => (Op)new Append(l.ToArray()))),
		(4, Gen.Bool.Select(r => (Op)new Finish(r))),
		(1, Gen.Const((Op)new GiveBack())),
		(1, Gen.Enum<Crash>().Select(c => (Op)new Restart(c))));

	private sealed class Frame(string[] records)
	{
		public string[] Records { get; } = records;
		public bool Ended { get; set; }
	}

	[Test]
	public async Task TheSpoolKeepsEveryPromiseAcrossGeneratedOperationsAndCrashes()
	{
		await Ops.List[1, 40].SampleAsync(async ops =>
		{
			var h = new SpoolHarness();
			void Configure(DiskSpoolOptions o)
			{
				o.SegmentMaxBytes = 1024;
				o.MaxBytes = 3 * 1024;
			o.DeadLetterOn = DeadLetterReason.None;
				o.FullMode = SpoolFullMode.DropNewest;
				o.Durability = SpoolDurability.FsyncPerBatch;
			}
			var spool = await h.StartAsync(Configure);
			var model = new List<Frame>();
			var rejected = 0;

			foreach (var op in ops)
			{
				switch (op)
				{
					case Append a:
						if (await spool.AppendAsync(SpoolHarness.Batch(a.Records), CancellationToken.None) == SpoolAppend.Appended)
							model.Add(new Frame(a.Records));
						break;
					case Finish f:
					{
						var lease = await Lease(spool);
						if (lease is null)
							break;
						var frame = model.First(m => !m.Ended);
						SpoolHarness.Records(lease.Batch).Should().Equal(frame.Records, "frames are leased in the order they were written");
						var results = frame.Records.Select((_, i) => f.Reject && i == 0 ? RecordResult.Reject(400) : RecordResult.Done).ToArray();
						rejected += results.Count(r => r.Outcome == RecordOutcome.Reject);
						spool.Complete(lease, results, false);
						frame.Ended = true;
						break;
					}
					case GiveBack:
					{
						var lease = await Lease(spool);
						if (lease is null)
							break;
						SpoolHarness.Records(lease.Batch).Should().Equal(model.First(m => !m.Ended).Records);
						spool.Release(lease, false);
						break;
					}
					case Restart r:
						if (r.How == Crash.Dispose)
							spool.Dispose();
						else if (r.How == Crash.Process)
							h.Faulty.CrashProcess();
						else
							h.Faulty.CrashMachine();
						spool = await h.StartAsync(Configure);
						// from the first batch that did not end on, they all come back, ended or not, and nothing before it does
						var first = model.FindIndex(m => !m.Ended);
						model = first < 0 ? [] : model.Skip(first).Select(m => new Frame(m.Records)).ToList();
						var back = new List<string[]>();
						var leases = new List<SpoolLease>();
						while (back.Count < model.Count)
						{
							var lease = await Lease(spool);
							if (lease is null)
								break;
							leases.Add(lease);
							back.Add(SpoolHarness.Records(lease.Batch));
						}
						back.Should().HaveCount(model.Count);
						for (var i = 0; i < back.Count; i++)
							back[i].Should().Equal(model[i].Records);
						foreach (var lease in leases)
							spool.Release(lease, false);
						break;
				}
				h.BytesOnDisk().Should().BeLessThanOrEqualTo(3 * 1024, "MaxBytes is a hard limit at every step");
				spool.Statistics.PendingRecords.Should().Be(model.Where(m => !m.Ended).Sum(m => m.Records.Length), "what is pending is what did not end");
			}
			spool.Statistics.RejectedRecords.Should().BeLessThanOrEqualTo(rejected);
			spool.Dispose();
		}, iter: 150);
	}

	private static async Task<SpoolLease?> Lease(DiskSpool spool)
	{
		// a lease waits for a batch that is not there: only ask when one is
		if (spool.Statistics.PendingRecords == 0)
			return null;
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		try
		{
			return await spool.LeaseAsync(cts.Token);
		}
		catch (OperationCanceledException)
		{
			return null;
		}
	}
}
