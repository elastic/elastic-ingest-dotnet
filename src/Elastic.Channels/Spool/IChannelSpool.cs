// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Channels.Spool;

/// <summary>
/// An outbox for a channel: batches of records are appended before they are exported, leased to an export, and removed once every record
/// of the batch reached an end. After a restart what was not removed is leased again, so delivery is at least once.
/// <para>A channel uses a spool when <see cref="BufferOptions.Spool"/> is set, and the channel has to support records
/// (see <c>BufferedChannelBase.SupportsRecords</c>). Implementations are in <c>Elastic.Channels.DiskSpooling</c>.</para>
/// </summary>
public interface IChannelSpool : IDisposable
{
	/// <summary>
	/// Opens the spool and finds what an earlier run left in it. Called once, before anything else. The channel does not append or lease
	/// until it completed.
	/// </summary>
	ValueTask<SpoolRecovery> RecoverAsync(CancellationToken ctx);

	/// <summary>
	/// Appends a batch. The batch is durable, as far as the spool promises it, when the task completes. The spool owns the batch from here on
	/// and disposes it when its records reached an end.
	/// </summary>
	/// <returns>
	/// <see cref="SpoolAppend.Appended"/>, or <see cref="SpoolAppend.NotDurable"/> when the spool is full and refuses the batch,
	/// which the channel then exports from memory without the spool.
	/// </returns>
	ValueTask<SpoolAppend> AppendAsync(RecordBatch batch, CancellationToken ctx);

	/// <summary>
	/// Waits for the next batch that is not leased, and leases it. A batch that was appended is leased before one that was appended later.
	/// The spool may hold a lease back, for example while its circuit is open after the destination failed as a whole.
	/// </summary>
	/// <returns>The lease, or <c>null</c> when <see cref="CompleteAdding"/> was called and nothing is left to lease.</returns>
	ValueTask<SpoolLease?> LeaseAsync(CancellationToken ctx);

	/// <summary>
	/// Ends a lease: every record of the batch reached an end. <paramref name="results"/> has the end of each record, none of them
	/// <see cref="RecordOutcome.Pending"/> or <see cref="RecordOutcome.Retry"/>. The batch is removed, and rejected and exhausted records
	/// go to the dead letter queue if there is one.
	/// </summary>
	/// <param name="lease">The lease to end.</param>
	/// <param name="results">What happened to each record.</param>
	/// <param name="requestFailed">The last attempt failed as a whole, with no answer or an answer for the request and not for the records.</param>
	void Complete(SpoolLease lease, IReadOnlyList<RecordResult> results, bool requestFailed);

	/// <summary>
	/// Gives a lease back without ending it: the export did not finish, because the channel went away, or because the destination did not
	/// answer a probe. The batch stays in the spool and is leased again.
	/// </summary>
	/// <param name="lease">The lease to give back.</param>
	/// <param name="requestFailed">The last attempt failed as a whole.</param>
	void Release(SpoolLease lease, bool requestFailed);

	/// <summary>No batch will be appended any more: <see cref="LeaseAsync"/> returns <c>null</c> once every batch has ended.</summary>
	void CompleteAdding();

	/// <summary>Makes what was appended durable, and records how far the spool has been committed. Called when the channel is disposed.</summary>
	ValueTask FlushAsync(CancellationToken ctx);
}

/// <summary>What <see cref="IChannelSpool.RecoverAsync"/> found.</summary>
public readonly struct SpoolRecovery
{
	/// <summary>Creates the result.</summary>
	public SpoolRecovery(long records, long batches)
	{
		Records = records;
		Batches = batches;
	}

	/// <summary>The number of records that were left in the spool, and are exported again.</summary>
	public long Records { get; }

	/// <summary>The number of batches that were left in the spool.</summary>
	public long Batches { get; }
}

/// <summary>What happened to a batch that was appended.</summary>
public enum SpoolAppend
{
	/// <summary>The batch is in the spool.</summary>
	Appended,

	/// <summary>The spool did not take the batch, because it is full or failed, and the channel exports it from memory only.</summary>
	NotDurable
}

/// <summary>A batch that was handed to an export, until it is completed or released.</summary>
public sealed class SpoolLease
{
	/// <summary>Creates a lease.</summary>
	public SpoolLease(RecordBatch batch, bool isProbe = false, int? maxAttempts = null)
	{
		Batch = batch;
		IsProbe = isProbe;
		MaxAttempts = maxAttempts;
	}

	/// <summary>The records to export.</summary>
	public RecordBatch Batch { get; }

	/// <summary>Whether this is the one batch a spool lets through to see whether the destination is back.</summary>
	public bool IsProbe { get; }

	/// <summary>
	/// The most attempts the export may make for this batch, or <c>null</c> for the <see cref="BufferOptions.ExportMaxRetries"/> of the channel.
	/// A probe has one.
	/// </summary>
	public int? MaxAttempts { get; }
}
