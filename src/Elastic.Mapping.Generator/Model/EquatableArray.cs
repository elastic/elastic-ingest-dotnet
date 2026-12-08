// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections;
using System.Collections.Immutable;

namespace Elastic.Mapping.Generator.Model;

/// <summary>
/// An <see cref="ImmutableArray{T}"/> with value equality (element-wise, in order).
/// Records that hold a plain <see cref="ImmutableArray{T}"/> compare it by reference, so every re-run of
/// a transform produces a "modified" model and defeats the incremental cache.
/// </summary>
internal readonly struct EquatableArray<T>(ImmutableArray<T> array) : IEquatable<EquatableArray<T>>, IEnumerable<T>
{
	private readonly ImmutableArray<T> _array = array;

	public static EquatableArray<T> Empty => new(ImmutableArray<T>.Empty);

	public ImmutableArray<T> AsImmutableArray() => _array.IsDefault ? ImmutableArray<T>.Empty : _array;

	public int Length => _array.IsDefault ? 0 : _array.Length;

	public bool IsDefaultOrEmpty => _array.IsDefaultOrEmpty;

	public T this[int index] => AsImmutableArray()[index];

	public static implicit operator EquatableArray<T>(ImmutableArray<T> array) => new(array);

	public static implicit operator ImmutableArray<T>(EquatableArray<T> array) => array.AsImmutableArray();

	public bool Equals(EquatableArray<T> other)
	{
		var left = AsImmutableArray();
		var right = other.AsImmutableArray();
		if (left.Length != right.Length)
			return false;

		var comparer = EqualityComparer<T>.Default;
		for (var i = 0; i < left.Length; i++)
		{
			if (!comparer.Equals(left[i], right[i]))
				return false;
		}

		return true;
	}

	public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

	public override int GetHashCode()
	{
		var hash = 17;
		foreach (var item in AsImmutableArray())
			hash = unchecked(hash * 31 + (item is null ? 0 : EqualityComparer<T>.Default.GetHashCode(item)));
		return hash;
	}

	public ImmutableArray<T>.Enumerator GetEnumerator() => AsImmutableArray().GetEnumerator();

	IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)AsImmutableArray()).GetEnumerator();

	IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)AsImmutableArray()).GetEnumerator();

	public static bool operator ==(EquatableArray<T> left, EquatableArray<T> right) => left.Equals(right);

	public static bool operator !=(EquatableArray<T> left, EquatableArray<T> right) => !left.Equals(right);
}
