// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CA1513 // ObjectDisposedException.ThrowIf does not exist on the netstandard targets
#pragma warning disable VSTHRD003 // the task awaited is the TaskCompletionSource of the waiter, which this limiter completes itself

namespace Elastic.Channels;

/// <summary>
/// A number of export slots that several channels share. Each channel registers with a guaranteed number of slots; the rest is free for any of
/// them to borrow while nobody needs it back. A channel holds a slot for the whole of an export. See <c>architecture/export-concurrency</c> in the
/// documentation for the states and the rules this class follows.
/// <para>Nothing here reads a clock.</para>
/// </summary>
public sealed class ExportConcurrencyLimiter
{
	private readonly LockObject _gate = new();
	private readonly List<Registration> _registrations = [];
	private readonly List<Waiter> _waiters = [];
	private int _held;

	/// <param name="total">The number of exports that may run at the same time across all registered channels.</param>
	public ExportConcurrencyLimiter(int total)
	{
		if (total < 1)
			throw new ArgumentOutOfRangeException(nameof(total), total, "A limiter needs at least one slot.");
		Total = total;
	}

	/// <summary>The number of slots.</summary>
	public int Total { get; }

	/// <summary>The number of slots held right now, by all registrations.</summary>
	public int Held
	{
		get
		{
			lock (_gate)
				return _held;
		}
	}

	/// <summary>The number of acquisitions that wait for a slot right now.</summary>
	public int Waiting
	{
		get
		{
			lock (_gate)
				return _waiters.Count;
		}
	}

	/// <summary>
	/// Registers a channel. Its <paramref name="guaranteed"/> slots are kept free for it while it holds fewer: it is never made to wait for a slot another
	/// channel borrowed. Dispose the registration when the channel is done; its guarantee goes back to the pool.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The guarantee is negative.</exception>
	/// <exception cref="InvalidOperationException">The guarantees of all registrations together would be more than <see cref="Total"/>.</exception>
	public Registration Register(int guaranteed)
	{
		if (guaranteed < 0)
			throw new ArgumentOutOfRangeException(nameof(guaranteed), guaranteed, "A guarantee cannot be negative.");
		lock (_gate)
		{
			var committed = 0;
			foreach (var r in _registrations)
				committed += r.Guaranteed;
			if (committed + guaranteed > Total)
				throw new InvalidOperationException(
					$"The guarantees would add up to {committed + guaranteed}, more than the {Total} slots of the limiter. Lower the guarantees or raise the total."
				);
			var registration = new Registration(this, guaranteed);
			_registrations.Add(registration);
			return registration;
		}
	}

	// Guaranteed slots that are not held yet, over all registrations: kept free, so that no one else can take them.
	private int ReservedUnused()
	{
		var reserved = 0;
		foreach (var r in _registrations)
			if (r.Held < r.Guaranteed)
				reserved += r.Guaranteed - r.Held;
		return reserved;
	}

	// A registration may take a slot when one is free and either it holds less than its guarantee, or taking it leaves every guarantee covered.
	private bool CanGrant(Registration registration)
	{
		if (_held >= Total)
			return false;
		return registration.Held < registration.Guaranteed || Total - _held > ReservedUnused();
	}

	private void Grant(Registration registration)
	{
		_held++;
		registration.Held++;
	}

	// Runs after anything that can make a waiter eligible: a release or a deregistration. Gives a slot to each waiter that may take one, in the order
	// they came. One pass is enough: a slot taken never makes a waiter who was passed over eligible, because it leaves less free and no less reserved.
	private void Pump()
	{
		for (var i = 0; i < _waiters.Count;)
		{
			var waiter = _waiters[i];
			if (!CanGrant(waiter.Owner))
			{
				i++;
				continue;
			}
			_waiters.RemoveAt(i);
			Grant(waiter.Owner);
			_ = waiter.Completion.TrySetResult(new Lease(waiter.Owner));
		}
	}

	private void Release(Registration registration)
	{
		lock (_gate)
		{
			_held--;
			registration.Held--;
			Pump();
		}
	}

	/// <summary>One channel's place in a <see cref="ExportConcurrencyLimiter"/>.</summary>
	public sealed class Registration : IDisposable
	{
		private readonly ExportConcurrencyLimiter _limiter;

		internal Registration(ExportConcurrencyLimiter limiter, int guaranteed)
		{
			_limiter = limiter;
			Guaranteed = guaranteed;
		}

		/// <summary>The slots kept free for this registration while it holds fewer.</summary>
		public int Guaranteed { get; }

		internal int Held { get; set; }

		internal bool Disposed { get; set; }

		/// <summary>The number of slots this registration holds right now.</summary>
		public int HeldSlots
		{
			get
			{
				lock (_limiter._gate)
					return Held;
			}
		}

		/// <summary>Takes a slot if one is available to this registration right now, without waiting.</summary>
		/// <returns>The lease to dispose when the export is done, or <c>null</c> when it would have to wait.</returns>
		/// <exception cref="ObjectDisposedException">The registration was disposed.</exception>
		public Lease? TryAcquire()
		{
			lock (_limiter._gate)
			{
				if (Disposed)
					throw new ObjectDisposedException(nameof(Registration));
				if (!_limiter.CanGrant(this))
					return null;
				_limiter.Grant(this);
				return new Lease(this);
			}
		}

		/// <summary>Takes a slot, waiting for one when none is available to this registration.</summary>
		/// <param name="ctx">Stops the wait with an <see cref="OperationCanceledException"/>. A slot granted before it was cancelled is kept.</param>
		/// <exception cref="ObjectDisposedException">The registration was disposed before or while waiting.</exception>
		public ValueTask<Lease> AcquireAsync(CancellationToken ctx = default)
		{
			ctx.ThrowIfCancellationRequested();
			Waiter waiter;
			lock (_limiter._gate)
			{
				if (Disposed)
					throw new ObjectDisposedException(nameof(Registration));
				if (_limiter.CanGrant(this))
				{
					_limiter.Grant(this);
					return new ValueTask<Lease>(new Lease(this));
				}
				waiter = new Waiter(this);
				_limiter._waiters.Add(waiter);
			}

			return new ValueTask<Lease>(WaitAsync(waiter, ctx));
		}

		private static async Task<Lease> WaitAsync(Waiter waiter, CancellationToken ctx)
		{
			// the registration of the callback ends with the wait, so a long lived token does not collect one per acquisition
			using var registration = ctx.CanBeCanceled ? ctx.Register(static state => ((Waiter)state!).Cancel(), waiter) : default;
			return await waiter.Completion.Task.ConfigureAwait(false);
		}

		/// <summary>
		/// Ends the registration: its guarantee goes back to the pool and the acquisitions that wait for it fail. Leases it holds stay valid and give
		/// their slots back when they are disposed.
		/// </summary>
		public void Dispose()
		{
			lock (_limiter._gate)
			{
				if (Disposed)
					return;
				Disposed = true;
				_ = _limiter._registrations.Remove(this);
				for (var i = _limiter._waiters.Count - 1; i >= 0; i--)
				{
					var waiter = _limiter._waiters[i];
					if (waiter.Owner != this)
						continue;
					_limiter._waiters.RemoveAt(i);
					_ = waiter.Completion.TrySetException(new ObjectDisposedException(nameof(Registration)));
				}
				_limiter.Pump();
			}
		}

		internal void Cancelled(Waiter waiter)
		{
			lock (_limiter._gate)
			{
				// a waiter that was granted already is not in the queue, and keeps its lease
				if (_limiter._waiters.Remove(waiter))
					_ = waiter.Completion.TrySetCanceled();
			}
		}

		internal void GiveBack() => _limiter.Release(this);
	}

	/// <summary>A slot held for an export. Dispose it, once the export is over, to give the slot back. Disposing it again does nothing.</summary>
	public sealed class Lease : IDisposable
	{
		private readonly Registration _owner;
		private int _released;

		internal Lease(Registration owner) => _owner = owner;

		/// <inheritdoc />
		public void Dispose()
		{
			if (Interlocked.Exchange(ref _released, 1) == 0)
				_owner.GiveBack();
		}
	}

	internal sealed class Waiter(Registration owner)
	{
		public Registration Owner { get; } = owner;

		public TaskCompletionSource<Lease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public void Cancel() => Owner.Cancelled(this);
	}
}
