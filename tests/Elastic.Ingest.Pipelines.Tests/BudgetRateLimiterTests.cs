// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Ingest.Pipelines;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

public class BudgetRateLimiterTests
{
	private static (GuaranteedBudget Budget, BudgetRateLimiter Limiter) Create(long total = 4, long critical = 2, long bulk = 0)
	{
		var budget = new GuaranteedBudget(total);
		var classes = new Dictionary<string, GuaranteedBudget.Registration>
		{
			["critical"] = budget.Register(critical),
			["bulk"] = budget.Register(bulk)
		};
		return (budget, new BudgetRateLimiter(budget, classes));
	}

	[Test]
	public void ALeaseHoldsItsUnitsUntilDisposed()
	{
		var (budget, limiter) = Create();
		var lease = limiter.AttemptAcquire("bulk", 2);
		lease.IsAcquired.Should().BeTrue();
		budget.Held.Should().Be(2);
		lease.Dispose();
		budget.Held.Should().Be(0);
	}

	[Test]
	public void AFullBudgetRefusesWithAFailedLeaseAndCountsIt()
	{
		var (budget, limiter) = Create();
		using var all = limiter.AttemptAcquire("bulk", 2);
		using var rest = limiter.AttemptAcquire("critical", 2);
		var refused = limiter.AttemptAcquire("critical", 1);

		refused.IsAcquired.Should().BeFalse();
		budget.Held.Should().Be(4);
		var stats = limiter.GetStatistics("critical")!;
		stats.TotalSuccessfulLeases.Should().Be(2);
		stats.TotalFailedLeases.Should().Be(1);
		stats.CurrentAvailablePermits.Should().Be(0);
	}

	[Test]
	public void AGuaranteeHoldsAgainstAnotherClassBorrowing()
	{
		var (_, limiter) = Create(total: 4, critical: 2);
		using var borrowed = limiter.AttemptAcquire("bulk", 2);
		// bulk cannot take the two units critical is guaranteed
		limiter.AttemptAcquire("bulk", 1).IsAcquired.Should().BeFalse();
		limiter.AttemptAcquire("critical", 2).IsAcquired.Should().BeTrue();
	}

	[Test]
	public async Task AQueuedAcquireIsGrantedWhenALeaseIsDisposed()
	{
		var (_, limiter) = Create(total: 2, critical: 0);
		var first = limiter.AttemptAcquire("bulk", 2);
		var pending = limiter.AcquireAsync("critical", 1).AsTask();
		pending.IsCompleted.Should().BeFalse();
		limiter.GetStatistics("critical")!.CurrentQueuedCount.Should().Be(1);

		first.Dispose();
		using var granted = await pending.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		granted.IsAcquired.Should().BeTrue();
	}

	[Test]
	public async Task ACancelledQueuedAcquireLeavesNothingHeld()
	{
		var (budget, limiter) = Create(total: 1, critical: 0);
		using var held = limiter.AttemptAcquire("bulk", 1);
		using var cts = new CancellationTokenSource();
		var pending = limiter.AcquireAsync("critical", 1, cts.Token).AsTask();
		cts.Cancel();

		var act = async () => await pending.ConfigureAwait(false);
		await act.Should().ThrowAsync<OperationCanceledException>().ConfigureAwait(false);
		budget.Waiting.Should().Be(0);
		budget.Held.Should().Be(1);
	}

	[Test]
	public void AnUnknownPartitionIsAnError()
	{
		var (_, limiter) = Create();
		var act = () => limiter.AttemptAcquire("nope", 1);
		act.Should().Throw<ArgumentException>();
	}

	[Test]
	public void AZeroPermitProbeHoldsNothing()
	{
		var (budget, limiter) = Create(total: 1, critical: 0);
		using (var probe = limiter.AttemptAcquire("bulk", 0))
			probe.IsAcquired.Should().BeTrue();
		budget.Held.Should().Be(0);
		using var held = limiter.AttemptAcquire("bulk", 1);
		limiter.AttemptAcquire("bulk", 0).IsAcquired.Should().BeFalse();
	}
}
