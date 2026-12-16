// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Pipelines;

/// <summary>
/// The memory of an input channel, in bytes of an estimate: an event is paid for in the class's share of the host's memory budget when it is admitted,
/// and given back when the export of its batch ends, that is when every output has taken what the processor made of it.
/// </summary>
/// <remarks>
/// The size is whatever the pipeline's estimator says, not what the heap holds. What the outputs buffer afterwards is not charged here: it is bounded by their
/// own buffer sizes and, for a spooled output, by the disk budget. An instance must not be in flight twice at once.
/// </remarks>
internal sealed class MemoryAdmission<T> where T : class
{
	private readonly GuaranteedBudget.Registration _registration;
	private readonly Func<T, int> _size;
	private readonly long _total;
	private readonly ConditionalWeakTable<T, GuaranteedBudget.Lease> _leases = new();
	private long _refused;

	public MemoryAdmission(GuaranteedBudget budget, GuaranteedBudget.Registration registration, Func<T, int> size)
	{
		_registration = registration;
		_size = size;
		_total = budget.Total;
	}

	/// <summary>The bytes held by events that were admitted and whose export has not ended.</summary>
	public long HeldBytes => _registration.HeldUnits;

	/// <summary>The events refused by <see cref="TryAdmit"/> because the budget had no room.</summary>
	public long Refused => Interlocked.Read(ref _refused);

	// an event larger than the whole budget is charged the whole budget: it goes through alone instead of waiting for room that will never be
	private long Units(T item) => Math.Min(Math.Max(1, _size(item)), _total);

	public bool TryAdmit(T item)
	{
		var lease = _registration.TryAcquire(Units(item));
		if (lease == null)
		{
			_ = Interlocked.Increment(ref _refused);
			return false;
		}
		Track(item, lease);
		return true;
	}

	public async Task AdmitAsync(T item, CancellationToken ctx)
	{
		var lease = await _registration.AcquireAsync(Units(item), ctx).ConfigureAwait(false);
		Track(item, lease);
	}

	/// <summary>Charges a batch that is processed where it is written, as one lease for all of it, and waits for room. The lease is the caller's to dispose.</summary>
	public async ValueTask<GuaranteedBudget.Lease> AdmitBatchAsync(ReadOnlyMemory<T> batch, CancellationToken ctx)
	{
		long units = 0;
		for (var i = 0; i < batch.Length; i++)
			units += Math.Max(1, _size(batch.Span[i]));
		return _registration.TryAcquire(Math.Min(units, _total)) ?? await _registration.AcquireAsync(Math.Min(units, _total), ctx).ConfigureAwait(false);
	}

	public void Release(T item)
	{
		if (!_leases.TryGetValue(item, out var lease))
			return;
		_ = _leases.Remove(item);
		lease.Dispose();
	}

	private void Track(T item, GuaranteedBudget.Lease lease)
	{
		try
		{
			_leases.Add(item, lease);
		}
		catch (ArgumentException)
		{
			lease.Dispose();
			throw new InvalidOperationException(
				"This event instance is already in flight in the pipeline: a pipeline with a memory budget needs a new instance for each write."
			);
		}
	}
}
