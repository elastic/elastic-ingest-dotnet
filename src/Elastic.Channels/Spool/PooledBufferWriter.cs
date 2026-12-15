// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;

namespace Elastic.Channels.Spool;

/// <summary>An <see cref="IBufferWriter{T}"/> over one array rented from the pool, so a batch is serialized once into contiguous memory.</summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
	private byte[] _buffer;
	private int _written;

	public PooledBufferWriter(int initialCapacity = 4096) => _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));

	/// <summary>The number of bytes written.</summary>
	public int WrittenCount => _written;

	/// <summary>The bytes written.</summary>
	public ReadOnlyMemory<byte> WrittenMemory => new(_buffer, 0, _written);

	public void Advance(int count)
	{
		if (count < 0 || _written + count > _buffer.Length)
			throw new ArgumentOutOfRangeException(nameof(count));
		_written += count;
	}

	public Memory<byte> GetMemory(int sizeHint = 0)
	{
		Grow(sizeHint);
		return _buffer.AsMemory(_written);
	}

	public Span<byte> GetSpan(int sizeHint = 0)
	{
		Grow(sizeHint);
		return _buffer.AsSpan(_written);
	}

	private void Grow(int sizeHint)
	{
		if (sizeHint < 1)
			sizeHint = 1;
		if (_buffer.Length - _written >= sizeHint)
			return;
		var larger = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _written + sizeHint));
		Buffer.BlockCopy(_buffer, 0, larger, 0, _written);
		ArrayPool<byte>.Shared.Return(_buffer);
		_buffer = larger;
	}

	public void Dispose()
	{
		var buffer = _buffer;
		_buffer = [];
		_written = 0;
		if (buffer.Length > 0)
			ArrayPool<byte>.Shared.Return(buffer);
	}
}
