// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// A <see cref="GuaranteedBudget"/> seen as the BCL's <see cref="PartitionedRateLimiter{TResource}"/>, so that anything written against
/// <c>System.Threading.RateLimiting</c> (ASP.NET Core middleware, <c>HttpClient</c> handlers, an input that wants to be throttled) can draw on the
/// host's budgets. The partition key is the name of a priority class; a permit is one unit of the budget; a lease holds its units until it is disposed.
/// </summary>
/// <remarks>
/// The limiter does not own the registrations or the budget: the host does, and disposing the limiter releases nothing. A queued
/// <see cref="RateLimiter.AcquireAsync"/> is granted in the budget's order and counts towards the class's reclaim, as any other acquisition.
/// </remarks>
public sealed class BudgetRateLimiter : PartitionedRateLimiter<string>
{
	private readonly GuaranteedBudget _budget;
	private readonly IReadOnlyDictionary<string, GuaranteedBudget.Registration> _classes;
	private long _successful;
	private long _failed;

	/// <summary>Creates the limiter over one registration per partition key.</summary>
	public BudgetRateLimiter(GuaranteedBudget budget, IReadOnlyDictionary<string, GuaranteedBudget.Registration> classes)
	{
		_budget = budget ?? throw new ArgumentNullException(nameof(budget));
		_classes = classes ?? throw new ArgumentNullException(nameof(classes));
	}

	/// <inheritdoc />
	public override RateLimiterStatistics? GetStatistics(string resourceID)
	{
		_ = Find(resourceID);
		var available = (int)Math.Min(int.MaxValue, Math.Max(0, _budget.Total - _budget.Held));
		return new RateLimiterStatistics
		{
			CurrentAvailablePermits = available,
			CurrentQueuedCount = _budget.Waiting,
			TotalSuccessfulLeases = Interlocked.Read(ref _successful),
			TotalFailedLeases = Interlocked.Read(ref _failed)
		};
	}

	/// <inheritdoc />
	protected override RateLimitLease AttemptAcquireCore(string resourceID, int permitCount)
	{
		var registration = Find(resourceID);
		if (permitCount == 0)
			return Count(_budget.Held < _budget.Total ? new BudgetLease(null) : null);
		return Count(registration.TryAcquire(permitCount) is { } lease ? new BudgetLease(lease) : null);
	}

	/// <inheritdoc />
	protected override async ValueTask<RateLimitLease> AcquireAsyncCore(string resourceID, int permitCount, CancellationToken cancellationToken)
	{
		var registration = Find(resourceID);
		if (permitCount == 0)
			return Count(_budget.Held < _budget.Total ? new BudgetLease(null) : null);
		var lease = await registration.AcquireAsync(permitCount, cancellationToken).ConfigureAwait(false);
		return Count(new BudgetLease(lease));
	}

	private GuaranteedBudget.Registration Find(string key) =>
		_classes.TryGetValue(key, out var registration)
			? registration
			: throw new ArgumentException($"'{key}' is not a priority class of this budget.", nameof(key));

	private RateLimitLease Count(BudgetLease? lease)
	{
		if (lease != null)
		{
			_ = Interlocked.Increment(ref _successful);
			return lease;
		}
		_ = Interlocked.Increment(ref _failed);
		return BudgetLease.Failed;
	}

	private sealed class BudgetLease(GuaranteedBudget.Lease? lease) : RateLimitLease
	{
		public static readonly BudgetLease Failed = new(null)
		{
			_acquired = false
		};

		private bool _acquired = true;

		public override bool IsAcquired => _acquired;

		public override IEnumerable<string> MetadataNames => [];

		public override bool TryGetMetadata(string metadataName, out object? metadata)
		{
			metadata = null;
			return false;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				lease?.Dispose();
			base.Dispose(disposing);
		}
	}
}
