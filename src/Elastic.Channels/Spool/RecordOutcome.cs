// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Channels.Spool;

/// <summary>What an export meant for one record of a batch.</summary>
public enum RecordOutcome
{
	/// <summary>No outcome yet. A record that is still pending when an export is cut short stays in the spool.</summary>
	Pending = 0,

	/// <summary>The destination took the record.</summary>
	Done,

	/// <summary>The destination did not take the record now, and may later: send it again.</summary>
	Retry,

	/// <summary>The destination refused the record and will always refuse it: it leaves the spool, into the dead letter queue when there is one.</summary>
	Reject,

	/// <summary>The record was sent again as often as <see cref="BufferOptions.ExportMaxRetries"/> allows and is still failing: it leaves the spool like a rejected one.</summary>
	Exhausted
}

/// <summary>What an export said about one record: the outcome, and for a rejected record what the destination said.</summary>
public readonly struct RecordResult
{
	/// <summary>Creates a result.</summary>
	public RecordResult(RecordOutcome outcome, int status = 0, ReadOnlyMemory<byte> error = default)
	{
		Outcome = outcome;
		Status = status;
		Error = error;
	}

	/// <summary>The outcome.</summary>
	public RecordOutcome Outcome { get; }

	/// <summary>The status of the item, such as the HTTP status of a bulk item, or <c>0</c> when there is none.</summary>
	public int Status { get; }

	/// <summary>The error the destination gave for the item, as it came (JSON for a bulk item), kept in the dead letter queue.</summary>
	public ReadOnlyMemory<byte> Error { get; }

	/// <summary>The record was taken.</summary>
	public static RecordResult Done => new(RecordOutcome.Done);

	/// <summary>The record is to be sent again.</summary>
	public static RecordResult Retry => new(RecordOutcome.Retry);

	/// <summary>The record is refused.</summary>
	public static RecordResult Reject(int status = 0, ReadOnlyMemory<byte> error = default) => new(RecordOutcome.Reject, status, error);
}
