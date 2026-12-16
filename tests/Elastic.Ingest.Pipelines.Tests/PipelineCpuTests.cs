// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>The processing time of a class as a token bucket on the clock of the host: nothing waits until the class is in debt, and the debt is paid back at the rate of its cores.</summary>
public class PipelineCpuTests
{
	private static readonly TimeSpan Burst = TimeSpan.FromSeconds(1);

	[Test]
	public void AClassWithinItsShareDoesNotWait()
	{
		var time = new FakeTimeProvider();
		var budget = new CpuBudget(0.5, Burst, time);
		budget.Debit(TimeSpan.FromMilliseconds(500));
		budget.Delay().Should().Be(TimeSpan.Zero, "the bucket holds half a second and half a second was used");
	}

	[Test]
	public void ADebtIsPaidBackAtTheRateOfTheCores()
	{
		var time = new FakeTimeProvider();
		var budget = new CpuBudget(0.5, Burst, time);
		budget.Debit(TimeSpan.FromMilliseconds(300));
		budget.Delay().Should().Be(TimeSpan.Zero, "0.2 s are left in the bucket of 0.5 s");
		budget.Debit(TimeSpan.FromMilliseconds(400));
		budget.Delay().Should().Be(TimeSpan.FromMilliseconds(400), "0.2 s of debt at half a core is 0.4 s");

		time.Advance(TimeSpan.FromMilliseconds(200));
		budget.Delay().Should().Be(TimeSpan.FromMilliseconds(200), "0.1 s of the debt was paid back in 0.2 s");
		time.Advance(TimeSpan.FromMilliseconds(200));
		budget.Delay().Should().Be(TimeSpan.Zero);
	}

	[Test]
	public void AnIdleClassSavesNoMoreThanItsBurst()
	{
		var time = new FakeTimeProvider();
		var budget = new CpuBudget(0.5, Burst, time);
		time.Advance(TimeSpan.FromHours(1));

		budget.Debit(TimeSpan.FromMilliseconds(500)); // what the burst holds
		budget.Delay().Should().Be(TimeSpan.Zero);
		budget.Debit(TimeSpan.FromMilliseconds(500)); // the hour of idling saved nothing more
		budget.Delay().Should().Be(TimeSpan.FromMilliseconds(1000));
	}

	[Test]
	public void TheBucketNeverCreatesATimer()
	{
		var time = new RecordingTimeProvider();
		var budget = new CpuBudget(0.5, Burst, time);
		for (var i = 0; i < 100; i++)
		{
			budget.Debit(TimeSpan.FromMilliseconds(10));
			time.Advance(TimeSpan.FromSeconds(1));
			_ = budget.Delay();
		}
		time.TimersCreated.Should().Be(0, "it only does arithmetic when asked: an idle host pays nothing");
	}

	[Test]
	public async Task ABatchWaitsOnlyWhenItsClassIsInDebtAndTheOtherClassesAreNotHeldBack()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		var options = PipelineHostTests.HostOptions(dir.Path);
		options.Classes["bulk"].MaxCpuCores = 0.5;
		options.Classes["bulk"].CpuBurst = Burst;
		// every batch of bulk costs 400 ms of the clock; the clock is shared, so critical must not move it or it would pay the debt of bulk
		void Slow(ReadOnlySpan<Item> input, System.Collections.Generic.List<Item> output)
		{
			time.Advance(TimeSpan.FromMilliseconds(400));
			PipelineHostTests.KeepAll(input, output);
		}
		using var host = new PipelineHostBuilder(options, time)
			.AddPipeline<Item, Item>("bulk", "bulk", Slow, p => p.AddOutput("out", PipelineHostTests.Direct(_ => { })))
			.AddPipeline<Item, Item>("critical", "critical", PipelineHostTests.KeepAll, p => p.AddOutput("out", PipelineHostTests.Direct(_ => { })))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var bulk = host.Get<Item, Item>("bulk");
		var critical = host.Get<Item, Item>("critical");
		Item[] One(int id) => [new Item(id)];

		await bulk.WriteBatchAsync(One(0)).ConfigureAwait(false); // 0.5 saved, 0.4 used (and 0.2 earned while it ran)
		await bulk.WriteBatchAsync(One(1)).ConfigureAwait(false); // within the share at the start: it runs, and ends in debt of 0.1 s
		bulk.CpuThrottledBatches.Should().Be(0, "neither was in debt when it started");

		var third = bulk.WriteBatchAsync(One(2)).AsTask();
		third.IsCompleted.Should().BeFalse("the class is in debt: 0.1 s at half a core is 0.2 s of waiting");
		await critical.WriteBatchAsync(One(100)).ConfigureAwait(false);
		critical.ProcessedBatches.Should().Be(1, "a class without a limit is not held back by another");

		time.Advance(TimeSpan.FromMilliseconds(100));
		third.IsCompleted.Should().BeFalse("only half the debt is paid");
		time.Advance(TimeSpan.FromMilliseconds(150));
		await third.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

		bulk.CpuThrottledBatches.Should().Be(1);
		bulk.CpuThrottledTime.Should().BeGreaterThan(TimeSpan.Zero);
		bulk.ProcessedBatches.Should().Be(3);
	}

	[Test]
	public void TheGuardsRefuseANegativeShareAndABurstOfNothing()
	{
		var options = PipelineHostTests.HostOptions("x");
		options.Classes["bulk"].MaxCpuCores = -1;
		options.Classes["normal"].MaxCpuCores = 1;
		options.Classes["normal"].CpuBurst = TimeSpan.Zero;

		var errors = PipelineHostGuards.Check(options, []);

		errors.Should().Contain(e => e.Contains("'bulk': MaxCpuCores cannot be negative"));
		errors.Should().Contain(e => e.Contains("'normal': CpuBurst must be positive"));
	}
}
