// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.IO;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// Finds the end of the first record in the bytes that were read so far: the way a spool cuts a stream of bytes (a request body, a socket) into
/// records without understanding more of them than it has to.
/// </summary>
/// <param name="buffer">The bytes, starting at the start of a record.</param>
/// <param name="length">The length of the first record, including its line ending, when it is all there.</param>
/// <returns><c>true</c> when the first record is complete; <c>false</c> when more bytes are needed.</returns>
/// <exception cref="InvalidDataException">Thrown when the bytes cannot be the start of a record.</exception>
public delegate bool RecordSplitter(in ReadOnlySequence<byte> buffer, out long length);

/// <summary>The splitters that ship with the spool.</summary>
public static class RecordSplitters
{
	// the name of an action is the first thing in its line, so no more than this is looked at
	private const int ActionPrefix = 48;

	/// <summary>A record is a line, up to and including its <c>\n</c>.</summary>
	public static RecordSplitter Lines { get; } = SplitLine;

	/// <summary>
	/// A record is a bulk operation of the Elasticsearch bulk API in NDJSON: the action line, and the source line after it unless the action is
	/// <c>delete</c>. Only the name of the action is read, so a record is never parsed and never copied by the splitter.
	/// </summary>
	public static RecordSplitter BulkOperations { get; } = SplitBulkOperation;

	private static bool SplitLine(in ReadOnlySequence<byte> buffer, out long length)
	{
		var position = buffer.PositionOf((byte)'\n');
		if (position is null)
		{
			length = 0;
			return false;
		}
		length = buffer.Slice(0, position.Value).Length + 1;
		return true;
	}

	private static bool SplitBulkOperation(in ReadOnlySequence<byte> buffer, out long length)
	{
		length = 0;
		var end = buffer.PositionOf((byte)'\n');
		if (end is null)
			return false;
		var action = buffer.Slice(0, end.Value);
		var first = action.Length + 1;
		if (IsDelete(action))
		{
			length = first;
			return true;
		}
		var source = buffer.Slice(buffer.GetPosition(first));
		var sourceEnd = source.PositionOf((byte)'\n');
		if (sourceEnd is null)
			return false;
		length = first + source.Slice(0, sourceEnd.Value).Length + 1;
		return true;
	}

	// `{"delete":` with whitespace allowed where JSON allows it; anything that is not an object with one of the four actions is not a bulk body
	private static bool IsDelete(in ReadOnlySequence<byte> line)
	{
		Span<byte> head = stackalloc byte[ActionPrefix];
		var take = (int)Math.Min(ActionPrefix, line.Length);
		line.Slice(0, take).CopyTo(head);
		head = head.Slice(0, take);

		var i = SkipWhitespace(head, 0);
		if (i >= head.Length || head[i] != (byte)'{')
			throw new InvalidDataException("A bulk operation starts with '{'.");
		i = SkipWhitespace(head, i + 1);
		if (i >= head.Length || head[i] != (byte)'"')
			throw new InvalidDataException("A bulk operation starts with its action.");
		var from = ++i;
		while (i < head.Length && head[i] != (byte)'"')
			i++;
		if (i >= head.Length)
			throw new InvalidDataException("The action of a bulk operation was not found.");
		var name = head.Slice(from, i - from);
		if (name.SequenceEqual("delete"u8))
			return true;
		if (name.SequenceEqual("index"u8) || name.SequenceEqual("create"u8) || name.SequenceEqual("update"u8))
			return false;
		throw new InvalidDataException("A bulk operation is index, create, update or delete.");
	}

	private static int SkipWhitespace(ReadOnlySpan<byte> bytes, int at)
	{
		while (at < bytes.Length && (bytes[at] == (byte)' ' || bytes[at] == (byte)'\t' || bytes[at] == (byte)'\r'))
			at++;
		return at;
	}
}
