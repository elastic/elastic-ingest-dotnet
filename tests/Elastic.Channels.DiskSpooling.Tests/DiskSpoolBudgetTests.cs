// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>A spool on a shared <see cref="GuaranteedBudget"/>: one unit is one segment file.</summary>
public class DiskSpoolBudgetTests
{
	// two of these do not fit in a segment of 4096 bytes: every batch gets a segment of its own
	private static RecordBatch Big(string tag) => SpoolHarness.Batch(tag + new string('x', 3000));

	private static Task<DiskSpool> StartAsync(SpoolHarness h, string directory, GuaranteedBudget budget, SpoolFullMode mode, long guarantee = 0) =>
		h.StartAsync(o =>
		{
			o.Directory = directory;
			o.Budget = budget;
			o.BudgetGuarantee = guarantee;
			o.FullMode = mode;
			o.MaxBytes = 1024 * 1024;
			o.DeadLetterOn = DeadLetterReason.None;
		});

	private static async Task<bool> UntilAsync(Func<bool> condition)
	{
		for (var i = 0; i < 200 && !condition(); i++)
			await Task.Delay(25);
		return condition();
	}

	[Test]
	public async Task EverySegmentHoldsOneUnitAndGivesItBackWhenItIsDeleted()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(10);
		using var spool = await StartAsync(h, "/a", budget, SpoolFullMode.Wait);
		for (var i = 0; i < 3; i++)
			(await spool.AppendAsync(Big("b" + i), CancellationToken.None)).Should().Be(SpoolAppend.Appended);
		budget.Held.Should().Be(3);
		spool.Statistics.BudgetUnits.Should().Be(3);

		(await SpoolHarness.DrainAsync(spool)).Should().HaveCount(3);

		// the segment that is still written to stays
		budget.Held.Should().Be(1);
		budget.Held.Should().Be(spool.Statistics.Segments);
	}

	[Test]
	public async Task ASpoolWithoutUnitsWaitsForOneAndAppendsWhenAnotherSegmentGoes()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(2);
		using var spool = await StartAsync(h, "/a", budget, SpoolFullMode.Wait);
		await spool.AppendAsync(Big("one"), CancellationToken.None);
		await spool.AppendAsync(Big("two"), CancellationToken.None);

		var third = spool.AppendAsync(Big("three"), CancellationToken.None).AsTask();
		await Task.Delay(100);
		third.IsCompleted.Should().BeFalse("the budget has no unit for a third segment");

		var lease = await spool.LeaseAsync(CancellationToken.None);
		spool.Complete(lease!, SpoolHarness.All(lease!.Batch.Count, RecordResult.Done), false);
		lease.Batch.Dispose();

		(await UntilAsync(() => third.IsCompleted)).Should().BeTrue();
		(await third).Should().Be(SpoolAppend.Appended);
		budget.Held.Should().BeLessThanOrEqualTo(2);
	}

	[Test]
	public async Task DropNewestDoesNotWaitForAUnit()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(1);
		using var spool = await StartAsync(h, "/a", budget, SpoolFullMode.DropNewest);
		(await spool.AppendAsync(Big("one"), CancellationToken.None)).Should().Be(SpoolAppend.Appended);
		(await spool.AppendAsync(Big("two"), CancellationToken.None)).Should().Be(SpoolAppend.NotDurable);
		spool.Statistics.NotDurableRecords.Should().Be(1);
	}

	[Test]
	public async Task DropOldestEvictsItsOwnOldestSegmentForAUnit()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(2);
		using var spool = await StartAsync(h, "/a", budget, SpoolFullMode.DropOldest);
		await spool.AppendAsync(Big("one"), CancellationToken.None);
		await spool.AppendAsync(Big("two"), CancellationToken.None);
		(await spool.AppendAsync(Big("three"), CancellationToken.None)).Should().Be(SpoolAppend.Appended);
		spool.Statistics.EvictedRecords.Should().Be(1);
		budget.Held.Should().Be(2);
	}

	[Test]
	public async Task ASpoolInsideItsGuaranteeTakesSegmentsBackFromOneThatBorrowed()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(3);
		using var borrower = await StartAsync(h, "/a", budget, SpoolFullMode.DropOldest);
		for (var i = 0; i < 3; i++)
			await borrower.AppendAsync(Big("a" + i), CancellationToken.None);
		budget.Held.Should().Be(3);
		// registered after the borrower took everything: its guarantee is covered by what the borrower gives back
		using var guaranteed = await StartAsync(h, "/b", budget, SpoolFullMode.Wait, guarantee: 1);

		var append = guaranteed.AppendAsync(Big("b"), CancellationToken.None).AsTask();

		(await UntilAsync(() => append.IsCompleted)).Should().BeTrue("the borrower evicts its oldest segment when it is asked");
		(await append).Should().Be(SpoolAppend.Appended);
		borrower.Statistics.EvictedRecords.Should().BeGreaterThan(0);
		guaranteed.Statistics.BudgetUnits.Should().Be(1);
	}

	[Test]
	public async Task ASpoolInWaitModeIsNotAskedToGiveSegmentsBack()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(2);
		using var borrower = await StartAsync(h, "/a", budget, SpoolFullMode.Wait);
		await borrower.AppendAsync(Big("a1"), CancellationToken.None);
		await borrower.AppendAsync(Big("a2"), CancellationToken.None);
		using var guaranteed = await StartAsync(h, "/b", budget, SpoolFullMode.Wait, guarantee: 1);

		var append = guaranteed.AppendAsync(Big("b"), CancellationToken.None).AsTask();
		await Task.Delay(200);
		append.IsCompleted.Should().BeFalse();
		borrower.Statistics.EvictedRecords.Should().Be(0);

		// the borrower works through a segment: its unit goes to the one that waits
		var lease = await borrower.LeaseAsync(CancellationToken.None);
		borrower.Complete(lease!, SpoolHarness.All(lease!.Batch.Count, RecordResult.Done), false);
		lease.Batch.Dispose();
		(await UntilAsync(() => append.IsCompleted)).Should().BeTrue();
	}

	[Test]
	public async Task ASegmentWithABatchInFlightIsNotGivenBack()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(2);
		using var borrower = await StartAsync(h, "/a", budget, SpoolFullMode.DropOldest);
		await borrower.AppendAsync(Big("a1"), CancellationToken.None);
		await borrower.AppendAsync(Big("a2"), CancellationToken.None);
		using var guaranteed = await StartAsync(h, "/b", budget, SpoolFullMode.Wait, guarantee: 1);
		var inFlight = await borrower.LeaseAsync(CancellationToken.None);

		var append = guaranteed.AppendAsync(Big("b"), CancellationToken.None).AsTask();
		await Task.Delay(200);

		append.IsCompleted.Should().BeFalse("the oldest segment is being exported");
		borrower.Statistics.EvictedRecords.Should().Be(0);
		borrower.Complete(inFlight!, SpoolHarness.All(inFlight!.Batch.Count, RecordResult.Done), false);
		inFlight.Batch.Dispose();
		(await UntilAsync(() => append.IsCompleted)).Should().BeTrue();
	}

	[Test]
	public async Task DisposingTheSpoolGivesItsUnitsBack()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(5);
		var spool = await StartAsync(h, "/a", budget, SpoolFullMode.Wait);
		await spool.AppendAsync(Big("one"), CancellationToken.None);
		await spool.AppendAsync(Big("two"), CancellationToken.None);
		budget.Held.Should().Be(2);

		spool.Dispose();

		budget.Held.Should().Be(0);
	}

	[Test]
	public async Task ASpoolThatRestartsTakesUnitsForTheSegmentsItFinds()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(5);
		using (var first = await StartAsync(h, "/a", budget, SpoolFullMode.Wait))
		{
			await first.AppendAsync(Big("one"), CancellationToken.None);
			await first.AppendAsync(Big("two"), CancellationToken.None);
		}
		budget.Held.Should().Be(0);

		using var second = await StartAsync(h, "/a", budget, SpoolFullMode.Wait);

		budget.Held.Should().Be(2);
	}

	[Test]
	public async Task SegmentsThatARestartFoundWithoutAFreeUnitTakeUnitsWhenThereAreFreeOnes()
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(2);
		using (var first = await StartAsync(h, "/a", budget, SpoolFullMode.DropNewest))
		{
			await first.AppendAsync(Big("one"), CancellationToken.None);
			await first.AppendAsync(Big("two"), CancellationToken.None);
		}
		var other = await StartAsync(h, "/b", budget, SpoolFullMode.DropNewest);
		await other.AppendAsync(Big("x"), CancellationToken.None);
		await other.AppendAsync(Big("y"), CancellationToken.None);
		budget.Held.Should().Be(2);

		using var restarted = await StartAsync(h, "/a", budget, SpoolFullMode.DropNewest);

		restarted.Statistics.Segments.Should().Be(2);
		restarted.Statistics.BudgetUnits.Should().Be(0);
		restarted.Statistics.UnbudgetedSegments.Should().Be(2, "they are on disk, and the budget had no unit for them");
		other.Dispose();
		await restarted.AppendAsync(Big("three"), CancellationToken.None);
		restarted.Statistics.UnbudgetedSegments.Should().Be(0);
		restarted.Statistics.BudgetUnits.Should().Be(2, "the segments that were there first took the units");
	}

	[Test]
	[Arguments(1)]
	[Arguments(2)]
	[Arguments(3)]
	[Arguments(4)]
	[Arguments(5)]
	public async Task TwoSpoolsOnOneBudgetHoldExactlyTheirSegmentsWhateverTheyDo(int seed)
	{
		var h = new SpoolHarness();
		var budget = new GuaranteedBudget(4);
		var random = new Random(seed);
		var spools = new[]
		{
			await StartAsync(h, "/a", budget, SpoolFullMode.DropNewest),
			await StartAsync(h, "/b", budget, SpoolFullMode.DropOldest)
		};
		try
		{
			for (var step = 0; step < 150; step++)
			{
				var index = random.Next(2);
				var spool = spools[index];
				switch (random.Next(5))
				{
					case 0:
					case 1:
						await spool.AppendAsync(random.Next(2) == 0 ? Big("s" + step) : SpoolHarness.Batch("small" + step), CancellationToken.None);
						break;
					case 2:
					case 3:
						using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5)))
						{
							try
							{
								var lease = await spool.LeaseAsync(cts.Token);
								if (lease is not null)
								{
									spool.Complete(lease, SpoolHarness.All(lease.Batch.Count, RecordResult.Done), false);
									lease.Batch.Dispose();
								}
							}
							catch (OperationCanceledException)
							{
								// nothing to lease
							}
						}
						break;
					default:
						spool.Dispose();
						spools[index] = await StartAsync(h, index == 0 ? "/a" : "/b", budget, index == 0 ? SpoolFullMode.DropNewest : SpoolFullMode.DropOldest);
						break;
				}
				budget.Held.Should().BeLessThanOrEqualTo(budget.Total);
				budget.Held.Should().Be(spools[0].Statistics.BudgetUnits + spools[1].Statistics.BudgetUnits, $"step {step}");
				foreach (var s in spools)
					s.Statistics.BudgetUnits.Should().Be(s.Statistics.Segments, $"a unit per segment file, step {step}");
			}
		}
		finally
		{
			foreach (var s in spools)
				s.Dispose();
		}
		budget.Held.Should().Be(0);
	}
}
