// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers.Binary;
using System.IO.Hashing;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// The bytes of a segment, written down in one place. A segment starts with a 64 byte header and continues with batch frames:
/// <c>[u32 frameLength][u32 count][u64 firstRecordTicks][u64 xxh3(ends ‖ payload)][u32 ends × count][payload]</c>,
/// where <c>frameLength</c> is the length of the whole frame and every <c>end</c> is the end of a record in the payload.
/// A frame length of zero is the end of the written part of a segment.
/// <para>The header is the 64 bytes and then the <em>target</em>: the text a record is sent to, for Elasticsearch the bulk path and query it was
/// written under. Every frame of the segment has it, so a restart sends a record where it was meant to go even when the configuration changed.</para>
/// </summary>
internal static class SpoolFormat
{
	public const int HeaderSize = 64;
	public const int FramePrefixSize = 24;
	public const int CheckpointSlotSize = 64;
	public const uint Version = 2;

	/// <summary>The longest target, in UTF-8 bytes.</summary>
	public const int MaxTargetBytes = 2048;

	private static ReadOnlySpan<byte> SegmentMagic => "ELSPOOL1"u8;
	private static ReadOnlySpan<byte> CheckpointMagic => "ELSPCKP1"u8;

	/// <summary>The length of a header with a target of <paramref name="targetBytes"/> bytes: where the first frame starts.</summary>
	public static int HeaderLength(int targetBytes) => HeaderSize + targetBytes;

	public static void WriteHeader(Span<byte> destination, long sequence, long createdTicks, ReadOnlySpan<byte> target)
	{
		destination.Slice(0, HeaderSize).Clear();
		SegmentMagic.CopyTo(destination);
		BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8), Version);
		BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(16), sequence);
		BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(24), createdTicks);
		BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(32), (uint)target.Length);
		BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(40), XxHash3.HashToUInt64(target));
		BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(56), XxHash3.HashToUInt64(destination.Slice(0, 56)));
		target.CopyTo(destination.Slice(HeaderSize));
	}

	/// <summary>
	/// Whether the bytes are a header of this format, and how long its target is. A segment of another version, or one with a damaged header, is not.
	/// </summary>
	public static bool TryReadHeader(ReadOnlySpan<byte> source, out long sequence, out int targetLength)
	{
		sequence = 0;
		targetLength = 0;
		if (source.Length < HeaderSize || !source.Slice(0, 8).SequenceEqual(SegmentMagic))
			return false;
		if (BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(8)) != Version)
			return false;
		if (BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(56)) != XxHash3.HashToUInt64(source.Slice(0, 56)))
			return false;
		var length = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(32));
		if (length > MaxTargetBytes)
			return false;
		sequence = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(16));
		targetLength = (int)length;
		return true;
	}

	/// <summary>Whether the target bytes are the ones the header was written with.</summary>
	public static bool TargetMatches(ReadOnlySpan<byte> header, ReadOnlySpan<byte> target) =>
		BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(40)) == XxHash3.HashToUInt64(target);

	public static int FrameLength(int count, int payloadLength) => FramePrefixSize + 4 * count + payloadLength;

	public static ulong Checksum(ReadOnlySpan<byte> ends, ReadOnlySpan<byte> payload)
	{
		var hash = new XxHash3();
		hash.Append(ends);
		hash.Append(payload);
		return hash.GetCurrentHashAsUInt64();
	}

	public static void WritePrefix(Span<byte> destination, int frameLength, int count, long firstTicks, ulong checksum)
	{
		BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)frameLength);
		BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4), (uint)count);
		BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(8), firstTicks);
		BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(16), checksum);
	}

	public static long ReadTicks(ReadOnlySpan<byte> source) => BinaryPrimitives.ReadInt64LittleEndian(source.Slice(8));

	public static void ReadPrefix(ReadOnlySpan<byte> source, out uint frameLength, out uint count, out ulong checksum)
	{
		frameLength = BinaryPrimitives.ReadUInt32LittleEndian(source);
		count = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(4));
		checksum = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16));
	}

	/// <summary>One of the two slots of the checkpoint file. A slot that fails its checksum is as good as empty.</summary>
	public static void WriteCheckpoint(Span<byte> destination, ulong generation, long segment, long offset)
	{
		destination.Slice(0, CheckpointSlotSize).Clear();
		CheckpointMagic.CopyTo(destination);
		BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8), generation);
		BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(16), segment);
		BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(24), offset);
		BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(32), XxHash3.HashToUInt64(destination.Slice(0, 32)));
	}

	public static bool TryReadCheckpoint(ReadOnlySpan<byte> source, out ulong generation, out long segment, out long offset)
	{
		generation = 0;
		segment = 0;
		offset = 0;
		if (source.Length < CheckpointSlotSize || !source.Slice(0, 8).SequenceEqual(CheckpointMagic))
			return false;
		if (BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(32)) != XxHash3.HashToUInt64(source.Slice(0, 32)))
			return false;
		generation = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(8));
		segment = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(16));
		offset = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(24));
		return true;
	}
}
