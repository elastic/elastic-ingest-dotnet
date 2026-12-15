// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Channels.Spool;

/// <summary>
/// A place in a spool: the sequence number of a segment and an offset in it. Positions are ordered, so the cursors of a spool
/// (head, read, commit, checkpoint) can be compared.
/// </summary>
public readonly struct SpoolPosition : IComparable<SpoolPosition>, IEquatable<SpoolPosition>
{
	/// <summary>Creates a position.</summary>
	public SpoolPosition(long segment, long offset)
	{
		Segment = segment;
		Offset = offset;
	}

	/// <summary>The sequence number of the segment.</summary>
	public long Segment { get; }

	/// <summary>The offset in the segment.</summary>
	public long Offset { get; }

	/// <inheritdoc />
	public int CompareTo(SpoolPosition other) => Segment != other.Segment ? Segment.CompareTo(other.Segment) : Offset.CompareTo(other.Offset);

	/// <inheritdoc />
	public bool Equals(SpoolPosition other) => Segment == other.Segment && Offset == other.Offset;

	/// <inheritdoc />
	public override bool Equals(object? obj) => obj is SpoolPosition other && Equals(other);

	/// <inheritdoc />
	public override int GetHashCode() => unchecked((Segment.GetHashCode() * 397) ^ Offset.GetHashCode());

	/// <inheritdoc />
	public override string ToString() => $"{Segment}:{Offset}";

	/// <summary>Whether <paramref name="left"/> comes before <paramref name="right"/>.</summary>
	public static bool operator <(SpoolPosition left, SpoolPosition right) => left.CompareTo(right) < 0;

	/// <summary>Whether <paramref name="left"/> comes after <paramref name="right"/>.</summary>
	public static bool operator >(SpoolPosition left, SpoolPosition right) => left.CompareTo(right) > 0;

	/// <summary>Whether <paramref name="left"/> comes before <paramref name="right"/>, or is the same.</summary>
	public static bool operator <=(SpoolPosition left, SpoolPosition right) => left.CompareTo(right) <= 0;

	/// <summary>Whether <paramref name="left"/> comes after <paramref name="right"/>, or is the same.</summary>
	public static bool operator >=(SpoolPosition left, SpoolPosition right) => left.CompareTo(right) >= 0;

	/// <summary>Whether the two positions are the same.</summary>
	public static bool operator ==(SpoolPosition left, SpoolPosition right) => left.Equals(right);

	/// <summary>Whether the two positions differ.</summary>
	public static bool operator !=(SpoolPosition left, SpoolPosition right) => !left.Equals(right);
}
