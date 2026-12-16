// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CA1513 // ObjectDisposedException.ThrowIf does not exist on the netstandard targets
#pragma warning disable VSTHRD003 // the task awaited is the TaskCompletionSource of the waiter, which this budget completes itself

namespace Elastic.Channels;

/// <summary>How a <see cref="GuaranteedBudget"/> chooses among the registrations that wait for capacity that is not guaranteed to anyone.</summary>
public enum BudgetOrder
{
	/// <summary>The acquisition that came first is looked at first.</summary>
	Fifo,

	/// <summary>
	/// A waiter that is inside its guarantee goes first, in the order it came. After those, the registration that holds the least per unit of
	/// <see cref="GuaranteedBudget.Registration.Weight"/> goes first, and the order of arrival breaks a tie.
	/// </summary>
	Weighted
}

/// <summary>
/// An amount of something (export slots, bytes of memory, segments of a disk) that several registrations share. Each registration has a
/// <em>guarantee</em>, kept free for it while it holds less, and may borrow what nobody guarantees. This is the algorithm of
/// <see cref="ExportConcurrencyLimiter"/> (see <c>architecture/export-concurrency</c>) with three additions: an acquisition is for any number of units,
/// the borrowed capacity can be shared by weight, and a registration that borrowed is asked to give units back when a registration that is inside its
/// guarantee has to wait.
/// <para>Nothing here reads a clock.</para>
/// </summary>
public sealed class GuaranteedBudget
{
	private readonly LockObject _gate = new();
	private readonly List<Registration> _registrations = [];
	private readonly List<Waiter> _waiters = [];
	private readonly string _unit;
	private long _held;

	/// <param name="total">The units that may be held at the same time across all registrations.</param>
	/// <param name="order">How the registrations that wait for borrowed capacity are chosen. Defaults to <see cref="BudgetOrder.Fifo"/>.</param>
	public GuaranteedBudget(long total, BudgetOrder order = BudgetOrder.Fifo) : this(total, order, "units")
	{ }

	internal GuaranteedBudget(long total, BudgetOrder order, string unit)
	{
		if (total < 1)
			throw new ArgumentOutOfRangeException(nameof(total), total, "A budget needs at least one unit.");
		Total = total;
		Order = order;
		_unit = unit;
	}

	/// <summary>The units of the budget.</summary>
	public long Total { get; }

	/// <summary>How waiting registrations are chosen.</summary>
	public BudgetOrder Order { get; }

	/// <summary>The units held right now, by all registrations.</summary>
	public long Held
	{
		get
		{
			lock (_gate)
				return _held;
		}
	}

	/// <summary>The acquisitions that wait for units right now.</summary>
	public int Waiting
	{
		get
		{
			lock (_gate)
				return _waiters.Count;
		}
	}

	/// <summary>The guarantees of all registrations together.</summary>
	public long Guaranteed
	{
		get
		{
			lock (_gate)
				return GuaranteedUnsafe();
		}
	}

	/// <summary>
	/// Registers a holder. Its <paramref name="guaranteed"/> units are kept free for it while it holds fewer.
	/// </summary>
	/// <param name="guaranteed">The units kept free for this registration.</param>
	/// <param name="weight">Its share of the borrowed capacity relative to the others, for <see cref="BudgetOrder.Weighted"/>. At least <c>1</c>.</param>
	/// <param name="reclaim">
	/// Called, outside any lock, with the number of units wanted back when a registration inside its guarantee waits while this one holds more than its
	/// guarantee. It should dispose leases to give units back; the units it frees go to the waiter. It is called once per waiting acquisition, and it is
	/// free to give back less than asked, or nothing.
	/// </param>
	/// <exception cref="ArgumentOutOfRangeException">The guarantee is negative, or the weight is less than 1.</exception>
	/// <exception cref="InvalidOperationException">The guarantees of all registrations together would be more than <see cref="Total"/>.</exception>
	public Registration Register(long guaranteed, int weight = 1, Action<long>? reclaim = null)
	{
		if (guaranteed < 0)
			throw new ArgumentOutOfRangeException(nameof(guaranteed), guaranteed, "A guarantee cannot be negative.");
		if (weight < 1)
			throw new ArgumentOutOfRangeException(nameof(weight), weight, "A weight is at least 1.");
		lock (_gate)
		{
			var committed = GuaranteedUnsafe();
			if (committed + guaranteed > Total)
				throw new InvalidOperationException(
					$"The guarantees would add up to {committed + guaranteed}, more than the {Total} {_unit} of the limiter. Lower the guarantees or raise the total."
				);
			var registration = new Registration(this, guaranteed, weight, reclaim);
			_registrations.Add(registration);
			return registration;
		}
	}

	private long GuaranteedUnsafe()
	{
		long committed = 0;
		foreach (var r in _registrations)
			committed += r.Guaranteed;
		return committed;
	}

	// Guaranteed units that are not held yet, over all registrations: kept free, so that no one else can take them.
	private long ReservedUnused()
	{
		long reserved = 0;
		foreach (var r in _registrations)
			if (r.Held < r.Guaranteed)
				reserved += r.Guaranteed - r.Held;
		return reserved;
	}

	// The part of a request that lands inside the guarantee of its registration.
	private static long InsideGuarantee(Registration registration, long units) =>
		registration.Held >= registration.Guaranteed ? 0 : Math.Min(units, registration.Guaranteed - registration.Held);

	// A request may be granted when the units are free and either all of them are inside the guarantee of the registration, or taking the part that is
	// not leaves every guarantee covered. For one unit this is the rule of the limiter: inside the guarantee, or more free than reserved. A request
	// inside the guarantee does not look at the others: guarantees can be uncovered when a holder borrowed before they were registered, and it still
	// gets the next units that are free.
	private bool CanGrant(Registration registration, long units)
	{
		if (_held + units > Total)
			return false;
		var inside = InsideGuarantee(registration, units);
		return inside == units || Total - _held - units >= ReservedUnused() - inside;
	}

	private void Grant(Registration registration, long units)
	{
		_held += units;
		registration.Held += units;
	}

	// The waiter to serve next, or -1. A waiter that cannot take its units now is passed over; one that is smaller may go before it.
	private int PickNext()
	{
		var best = -1;
		for (var i = 0; i < _waiters.Count; i++)
		{
			var waiter = _waiters[i];
			if (!CanGrant(waiter.Owner, waiter.Units))
				continue;
			if (Order == BudgetOrder.Fifo)
				return i;
			if (best < 0 || Better(waiter, _waiters[best]))
				best = i;
		}
		return best;
	}

	// Weighted: inside the guarantee first, then the one that holds the least per unit of weight. The order of arrival breaks a tie, because the
	// candidate is only taken when it is strictly better than one that came before it.
	private static bool Better(Waiter candidate, Waiter current)
	{
		var candidateInside = InsideGuarantee(candidate.Owner, candidate.Units) == candidate.Units;
		var currentInside = InsideGuarantee(current.Owner, current.Units) == current.Units;
		if (candidateInside != currentInside)
			return candidateInside;
		if (candidateInside)
			return false;
		return candidate.Owner.Held * current.Owner.Weight < current.Owner.Held * candidate.Owner.Weight;
	}

	// Runs after anything that can make a waiter eligible: a release or a deregistration. Serves waiters until none that is left may take its units.
	private void Pump()
	{
		int next;
		while ((next = PickNext()) >= 0)
		{
			var waiter = _waiters[next];
			_waiters.RemoveAt(next);
			Grant(waiter.Owner, waiter.Units);
			_ = waiter.Completion.TrySetResult(new Lease(waiter.Owner, waiter.Units));
		}
	}

	// The registrations to ask for units back, with how many: for each waiter that is inside its guarantee and cannot take its units, the borrowers.
	// Each waiter is asked for once. Called under the lock; the callbacks run after it is released.
	private List<(Action<long> Reclaim, long Units)>? CollectReclaims()
	{
		List<(Action<long>, long)>? asks = null;
		foreach (var waiter in _waiters)
		{
			if (waiter.Reclaimed || InsideGuarantee(waiter.Owner, waiter.Units) != waiter.Units)
				continue;
			waiter.Reclaimed = true;
			var wanted = waiter.Units;
			for (var i = 0; i < _registrations.Count && wanted > 0; i++)
			{
				var borrower = _registrations[i];
				// what was asked of it already and not given back is not asked for again: together the asks never pass what it borrowed
				var excess = borrower.Held - borrower.Guaranteed - borrower.Asked;
				if (borrower == waiter.Owner || excess <= 0 || borrower.ReclaimCallback is null)
					continue;
				var ask = Math.Min(excess, wanted);
				wanted -= ask;
				borrower.Asked += ask;
				(asks ??= []).Add((borrower.ReclaimCallback, ask));
			}
		}
		return asks;
	}

	private static void Ask(List<(Action<long> Reclaim, long Units)>? asks)
	{
		if (asks is null)
			return;
		foreach (var (reclaim, units) in asks)
		{
			try
			{
				reclaim(units);
			}
			catch (Exception)
			{
				// a handler that fails gives nothing back, and the waiter waits for a release as it would without one: it must not break the budget
			}
		}
	}

	private void Release(Registration registration, long units)
	{
		List<(Action<long> Reclaim, long Units)>? asks;
		lock (_gate)
		{
			_held -= units;
			registration.Held -= units;
			registration.Asked = Math.Max(0, registration.Asked - units);
			Pump();
			asks = CollectReclaims();
		}
		Ask(asks);
	}

	/// <summary>One holder's place in a <see cref="GuaranteedBudget"/>.</summary>
	public sealed class Registration : IDisposable
	{
		private readonly GuaranteedBudget _budget;

		internal Registration(GuaranteedBudget budget, long guaranteed, int weight, Action<long>? reclaim)
		{
			_budget = budget;
			Guaranteed = guaranteed;
			Weight = weight;
			ReclaimCallback = reclaim;
		}

		/// <summary>The units kept free for this registration while it holds fewer.</summary>
		public long Guaranteed { get; }

		/// <summary>The share of the borrowed capacity, relative to the other registrations. Used by <see cref="BudgetOrder.Weighted"/>.</summary>
		public int Weight { get; }

		internal Action<long>? ReclaimCallback { get; }

		internal long Held { get; set; }

		// units asked of this registration to give back that it has not given back yet
		internal long Asked { get; set; }

		internal bool Disposed { get; set; }

		/// <summary>The units this registration holds right now.</summary>
		public long HeldUnits
		{
			get
			{
				lock (_budget._gate)
					return Held;
			}
		}

		/// <summary>Takes the units if they are available to this registration right now, without waiting.</summary>
		/// <returns>The lease to dispose when the units are no longer needed, or <c>null</c> when it would have to wait.</returns>
		/// <exception cref="ObjectDisposedException">The registration was disposed.</exception>
		/// <exception cref="ArgumentOutOfRangeException">The units are less than 1 or more than the total of the budget.</exception>
		public Lease? TryAcquire(long units = 1)
		{
			CheckUnits(units);
			lock (_budget._gate)
			{
				if (Disposed)
					throw new ObjectDisposedException(nameof(Registration));
				if (!_budget.CanGrant(this, units))
					return null;
				_budget.Grant(this, units);
				return new Lease(this, units);
			}
		}

		/// <summary>Takes the units, waiting for them when they are not available to this registration.</summary>
		/// <param name="units">The number of units.</param>
		/// <param name="ctx">Stops the wait with an <see cref="OperationCanceledException"/>. Units granted before it was cancelled are kept.</param>
		/// <exception cref="ObjectDisposedException">The registration was disposed before or while waiting.</exception>
		/// <exception cref="ArgumentOutOfRangeException">The units are less than 1 or more than the total of the budget.</exception>
		public ValueTask<Lease> AcquireAsync(long units = 1, CancellationToken ctx = default)
		{
			CheckUnits(units);
			ctx.ThrowIfCancellationRequested();
			Waiter waiter;
			List<(Action<long> Reclaim, long Units)>? asks;
			lock (_budget._gate)
			{
				if (Disposed)
					throw new ObjectDisposedException(nameof(Registration));
				if (_budget.CanGrant(this, units))
				{
					_budget.Grant(this, units);
					return new ValueTask<Lease>(new Lease(this, units));
				}
				waiter = new Waiter(this, units);
				_budget._waiters.Add(waiter);
				asks = _budget.CollectReclaims();
			}
			Ask(asks);

			return new ValueTask<Lease>(WaitAsync(waiter, ctx));
		}

		private void CheckUnits(long units)
		{
			if (units < 1 || units > _budget.Total)
				throw new ArgumentOutOfRangeException(nameof(units), units, $"An acquisition is for 1 to {_budget.Total} units.");
		}

		private static async Task<Lease> WaitAsync(Waiter waiter, CancellationToken ctx)
		{
			// the registration of the callback ends with the wait, so a long lived token does not collect one per acquisition
			using var registration = ctx.CanBeCanceled ? ctx.Register(static state => ((Waiter)state!).Cancel(), waiter) : default;
			return await waiter.Completion.Task.ConfigureAwait(false);
		}

		/// <summary>
		/// Ends the registration: its guarantee goes back to the pool and the acquisitions that wait for it fail. Leases it holds stay valid and give
		/// their units back when they are disposed.
		/// </summary>
		public void Dispose()
		{
			lock (_budget._gate)
			{
				if (Disposed)
					return;
				Disposed = true;
				_ = _budget._registrations.Remove(this);
				for (var i = _budget._waiters.Count - 1; i >= 0; i--)
				{
					var waiter = _budget._waiters[i];
					if (waiter.Owner != this)
						continue;
					_budget._waiters.RemoveAt(i);
					_ = waiter.Completion.TrySetException(new ObjectDisposedException(nameof(Registration)));
				}
				_budget.Pump();
			}
		}

		internal void Cancelled(Waiter waiter)
		{
			lock (_budget._gate)
			{
				// a waiter that was granted already is not in the queue, and keeps its lease
				if (_budget._waiters.Remove(waiter))
					_ = waiter.Completion.TrySetCanceled();
			}
		}

		internal void GiveBack(long units) => _budget.Release(this, units);
	}

	/// <summary>Units held. Dispose it, once they are no longer needed, to give them back. Disposing it again does nothing.</summary>
	public sealed class Lease : IDisposable
	{
		private readonly Registration _owner;
		private int _released;

		internal Lease(Registration owner, long units)
		{
			_owner = owner;
			Units = units;
		}

		/// <summary>The number of units this lease holds.</summary>
		public long Units { get; }

		/// <inheritdoc />
		public void Dispose()
		{
			if (Interlocked.Exchange(ref _released, 1) == 0)
				_owner.GiveBack(Units);
		}
	}

	internal sealed class Waiter(Registration owner, long units)
	{
		public Registration Owner { get; } = owner;

		public long Units { get; } = units;

		public bool Reclaimed { get; set; }

		public TaskCompletionSource<Lease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public void Cancel() => Owner.Cancelled(this);
	}
}
