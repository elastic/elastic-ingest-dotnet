// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;

namespace Elastic.Channels.DiskSpooling;

public sealed partial class DiskSpool
{
	/// <summary>
	/// The records of the spool as a <see cref="PipeReader"/>, for a consumer that copies them somewhere (a proxy, a response, another pipeline) instead of
	/// a channel that exports them. See <see cref="SpoolPipeReader"/> for when a batch ends.
	/// </summary>
	/// <param name="maxBufferedBytes">How many bytes the reader leases ahead of what the consumer advanced past. A batch is never split, so one can be larger.</param>
	public SpoolPipeReader CreateReader(long maxBufferedBytes = 1024 * 1024) => new(this, maxBufferedBytes);

	/// <summary>
	/// Cuts the bytes of <paramref name="reader"/> into records and appends them as batches, until the reader is completed: a request body
	/// (<c>HttpRequest.BodyReader</c>), a socket, the reader of a <see cref="Pipe"/>. A batch is appended when it is full, and before the read waits for more bytes,
	/// so what was read is on disk (as durable as <see cref="DiskSpoolOptions.Durability"/> says) when the connection is idle. With
	/// <see cref="SpoolFullMode.Wait"/> a full spool makes this wait, and the reader with it: the sender is slowed down by its pipe.
	/// <para>The reader is not completed here, the caller owns it. A record has to fit into the buffer of the pipe, and is not longer than
	/// <see cref="PipeAppendOptions.MaxRecordBytes"/>.</para>
	/// </summary>
	/// <returns>How many records were appended. A batch the spool refused (it is full and does not wait) ends the call, and is counted as not durable: the rest is not read.</returns>
	/// <exception cref="InvalidDataException">The bytes are not records for <paramref name="splitter"/>, or end in the middle of one.</exception>
	public async Task<PipeAppendResult> AppendFromAsync(
		PipeReader reader,
		RecordSplitter splitter,
		PipeAppendOptions? options = null,
		CancellationToken ctx = default
	)
	{
		options ??= new PipeAppendOptions();
		options.Validate();
		long appended = 0;
		long notDurable = 0;

		PooledBufferWriter? writer = null;
		var ends = new List<int>();

		async ValueTask<bool> FlushAsync()
		{
			if (writer is null || ends.Count == 0)
				return true;
			var batch = new RecordBatch(new ReadOnlySequence<byte>(writer.WrittenMemory), ends.ToArray(), null, writer)
			{
				Target = options.Target
			};
			var count = batch.Count;
			writer = null;
			ends.Clear();
			if (await AppendAsync(batch, ctx).ConfigureAwait(false) == SpoolAppend.Appended)
			{
				appended += count;
				return true;
			}
			batch.Dispose();
			notDurable += count;
			return false;
		}

		try
		{
			while (true)
			{
				var read = await reader.ReadAsync(ctx).ConfigureAwait(false);
				var buffer = read.Buffer;
				while (splitter(in buffer, out var length))
				{
					if (length <= 0 || length > buffer.Length)
						throw new InvalidDataException("A record splitter returned a length that is not in the buffer.");
					if (length > options.MaxRecordBytes)
						throw new InvalidDataException($"A record is longer than {options.MaxRecordBytes} bytes.");
					writer ??= new PooledBufferWriter((int)Math.Min(options.BatchMaxBytes, 64 * 1024));
					var record = buffer.Slice(0, length);
					var span = writer.GetSpan(checked((int)length));
					record.CopyTo(span);
					writer.Advance((int)length);
					ends.Add(writer.WrittenCount);
					buffer = buffer.Slice(length);

					if (ends.Count >= options.BatchMaxRecords || writer.WrittenCount >= options.BatchMaxBytes)
					{
						if (!await FlushAsync().ConfigureAwait(false))
						{
							reader.AdvanceTo(buffer.Start, buffer.Start);
							return new PipeAppendResult(appended, notDurable);
						}
					}
				}

				if (read.IsCompleted)
				{
					if (!buffer.IsEmpty)
						throw new InvalidDataException("The bytes end in the middle of a record.");
					var kept = await FlushAsync().ConfigureAwait(false);
					reader.AdvanceTo(buffer.End, buffer.End);
					return new PipeAppendResult(appended, notDurable);
				}
				if (buffer.Length > options.MaxRecordBytes)
					throw new InvalidDataException($"A record is longer than {options.MaxRecordBytes} bytes.");

				// what was read is made durable before the wait for more
				if (!await FlushAsync().ConfigureAwait(false))
				{
					reader.AdvanceTo(buffer.Start, buffer.Start);
					return new PipeAppendResult(appended, notDurable);
				}
				reader.AdvanceTo(buffer.Start, buffer.End);
			}
		}
		finally
		{
			writer?.Dispose();
		}
	}
}

/// <summary>How <see cref="DiskSpool.AppendFromAsync"/> cuts what it reads into batches.</summary>
public sealed class PipeAppendOptions
{
	/// <summary>Where the records are sent, kept with them (see <see cref="RecordBatch.Target"/>). <c>null</c> for the destination of the channel.</summary>
	public string? Target { get; set; }

	/// <summary>A batch is appended once it holds this many records. Defaults to 1000.</summary>
	public int BatchMaxRecords { get; set; } = 1000;

	/// <summary>A batch is appended once it holds this many bytes. Defaults to 1 MiB.</summary>
	public long BatchMaxBytes { get; set; } = 1024 * 1024;

	/// <summary>A record longer than this is an error, and the reader of a pipe is not buffered without end for it. Defaults to 16 MiB.</summary>
	public long MaxRecordBytes { get; set; } = 16 * 1024 * 1024;

	internal void Validate()
	{
		if (BatchMaxRecords < 1)
			throw new ArgumentOutOfRangeException(nameof(BatchMaxRecords), "A batch holds at least one record.");
		if (BatchMaxBytes < 1)
			throw new ArgumentOutOfRangeException(nameof(BatchMaxBytes), "A batch holds at least one byte.");
		if (MaxRecordBytes < 1)
			throw new ArgumentOutOfRangeException(nameof(MaxRecordBytes), "A record is at least one byte.");
	}
}

/// <summary>What <see cref="DiskSpool.AppendFromAsync"/> did.</summary>
public readonly struct PipeAppendResult(long records, long notDurableRecords)
{
	/// <summary>The records that are in the spool.</summary>
	public long Records { get; } = records;

	/// <summary>The records of the batch the spool refused, which ended the call. The caller answers its sender with a failure for these.</summary>
	public long NotDurableRecords { get; } = notDurableRecords;
}
