// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CA1513 // ObjectDisposedException.ThrowIf does not exist on the netstandard targets

namespace Elastic.Channels;

/// <summary>
/// A number of export slots that several channels share. Each channel registers with a guaranteed number of slots; the rest is free for any of
/// them to borrow while nobody needs it back. A channel holds a slot for the whole of an export. See <c>architecture/export-concurrency</c> in the
/// documentation for the states and the rules this class follows.
/// <para>The rules are those of <see cref="GuaranteedBudget"/>, with every acquisition for one slot and the waiters served in the order they came.</para>
/// <para>Nothing here reads a clock.</para>
/// </summary>
public sealed class ExportConcurrencyLimiter
{
	private readonly GuaranteedBudget _budget;

	/// <param name="total">The number of exports that may run at the same time across all registered channels.</param>
	public ExportConcurrencyLimiter(int total)
	{
		if (total < 1)
			throw new ArgumentOutOfRangeException(nameof(total), total, "A limiter needs at least one slot.");
		Total = total;
		_budget = new GuaranteedBudget(total, BudgetOrder.Fifo, "slots");
	}

	/// <summary>The number of slots.</summary>
	public int Total { get; }

	/// <summary>The number of slots held right now, by all registrations.</summary>
	public int Held => (int)_budget.Held;

	/// <summary>The number of acquisitions that wait for a slot right now.</summary>
	public int Waiting => _budget.Waiting;

	/// <summary>
	/// Registers a channel. Its <paramref name="guaranteed"/> slots are kept free for it while it holds fewer: it is never made to wait for a slot another
	/// channel borrowed. Dispose the registration when the channel is done; its guarantee goes back to the pool.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The guarantee is negative.</exception>
	/// <exception cref="InvalidOperationException">The guarantees of all registrations together would be more than <see cref="Total"/>.</exception>
	public Registration Register(int guaranteed) => new(_budget.Register(guaranteed));

	/// <summary>One channel's place in a <see cref="ExportConcurrencyLimiter"/>.</summary>
	public sealed class Registration : IDisposable
	{
		private readonly GuaranteedBudget.Registration _inner;

		internal Registration(GuaranteedBudget.Registration inner) => _inner = inner;

		/// <summary>The slots kept free for this registration while it holds fewer.</summary>
		public int Guaranteed => (int)_inner.Guaranteed;

		/// <summary>The number of slots this registration holds right now.</summary>
		public int HeldSlots => (int)_inner.HeldUnits;

		/// <summary>Takes a slot if one is available to this registration right now, without waiting.</summary>
		/// <returns>The lease to dispose when the export is done, or <c>null</c> when it would have to wait.</returns>
		/// <exception cref="ObjectDisposedException">The registration was disposed.</exception>
		public Lease? TryAcquire() => _inner.TryAcquire() is { } lease ? new Lease(lease) : null;

		/// <summary>Takes a slot, waiting for one when none is available to this registration.</summary>
		/// <param name="ctx">Stops the wait with an <see cref="OperationCanceledException"/>. A slot granted before it was cancelled is kept.</param>
		/// <exception cref="ObjectDisposedException">The registration was disposed before or while waiting.</exception>
		public async ValueTask<Lease> AcquireAsync(CancellationToken ctx = default) => new(await _inner.AcquireAsync(1, ctx).ConfigureAwait(false));

		/// <summary>
		/// Ends the registration: its guarantee goes back to the pool and the acquisitions that wait for it fail. Leases it holds stay valid and give
		/// their slots back when they are disposed.
		/// </summary>
		public void Dispose() => _inner.Dispose();
	}

	/// <summary>A slot held for an export. Dispose it, once the export is over, to give the slot back. Disposing it again does nothing.</summary>
	public sealed class Lease : IDisposable
	{
		private readonly GuaranteedBudget.Lease _inner;

		internal Lease(GuaranteedBudget.Lease inner) => _inner = inner;

		/// <inheritdoc />
		public void Dispose() => _inner.Dispose();
	}
}
