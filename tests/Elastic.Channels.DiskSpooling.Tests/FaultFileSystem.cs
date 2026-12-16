// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
#pragma warning disable CA1000 // the proxy is created for one interface at a time

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Reflection;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>
/// A file system that fails on purpose, over a <see cref="MockFileSystem"/>. A rule fails the <em>n</em>th matching call of an operation
/// with an exception; a quota fails writes that would take the volume past a size; <see cref="CrashMachine"/> cuts every file back to
/// the length it had at its last flush to the device, as a power loss does, and <see cref="CrashProcess"/> only lets go of the handles.
/// File and directory entries are taken to be durable the moment they are made: what is tested is the content of files.
/// </summary>
public sealed class FaultFileSystem : DelegatingFileSystem
{
	private readonly List<Rule> _rules = [];
	private readonly Dictionary<string, long> _synced = new(StringComparer.Ordinal);
	private readonly List<WeakReference<FaultStream>> _streams = [];
	private readonly object _gate = new();

	public FaultFileSystem(MockFileSystem inner)
		: base(inner) => Inner = inner;

	public MockFileSystem Inner { get; }

	/// <summary>The most bytes all files on the volume may take, or <c>null</c>. A write past it throws an <see cref="IOException"/> after writing what fits, as a full disk does.</summary>
	public long? Quota { get; set; }

	public int Faults { get; internal set; }

	/// <summary>Fails <paramref name="count"/> calls of <paramref name="operation"/> on paths that contain <paramref name="pathPart"/>, after skipping <paramref name="skip"/> of them.</summary>
	public void Fail(string operation, string pathPart = "", int skip = 0, int count = 1, Exception? exception = null) =>
		_rules.Add(new Rule(operation, pathPart, skip, count, exception ?? new IOException("injected")));

	public void ClearFaults() => _rules.Clear();

	private static string Normal(string path) => path.Replace('\\', '/');

	internal void Check(string operation, string path)
	{
		path = Normal(path);
		lock (_gate)
		{
			foreach (var rule in _rules)
			{
				if (rule.Operation != operation || !path.Contains(rule.PathPart, StringComparison.Ordinal))
					continue;
				if (rule.Skip > 0)
				{
					rule.Skip--;
					continue;
				}
				if (rule.Count <= 0)
					continue;
				rule.Count--;
				Faults++;
				throw rule.Exception;
			}
		}
	}

	internal void Synced(string path, long length)
	{
		// the spool says "/spool/x", the mock file system lists "C:\\spool\\x" on Windows: both are the same full path
		var key = Normal(Inner.Path.GetFullPath(path));
		lock (_gate)
			_synced[key] = length;
	}

	internal void Track(FaultStream stream)
	{
		lock (_gate)
			_streams.Add(new WeakReference<FaultStream>(stream));
	}

	public long VolumeBytesForTests() => VolumeBytes();

	internal long VolumeBytes() => Inner.AllFiles.Sum(f => Inner.FileInfo.New(f).Length);

	/// <summary>The process dies: every handle is gone, and what was written stays.</summary>
	public void CrashProcess()
	{
		lock (_gate)
		{
			foreach (var weak in _streams)
				if (weak.TryGetTarget(out var stream))
					stream.Abandon();
			_streams.Clear();
		}
	}

	/// <summary>The machine loses power: every file is cut back to its last flush to the device. A file that was never flushed is empty.</summary>
	public void CrashMachine(Func<string, long, long>? keepOfUnsynced = null)
	{
		CrashProcess();
		lock (_gate)
		{
			foreach (var path in Inner.AllFiles.ToArray())
			{
				var length = Inner.FileInfo.New(path).Length;
				var synced = _synced.GetValueOrDefault(Normal(path));
				if (length <= synced)
					continue;
				var keep = Math.Min(length, synced + (keepOfUnsynced?.Invoke(path, length - synced) ?? 0));
				var bytes = Inner.File.ReadAllBytes(path);
				Inner.File.WriteAllBytes(path, bytes.AsSpan(0, (int)keep).ToArray());
			}
		}
	}

	public override IFile File => FaultProxy<IFile>.Create(Inner.File, this);

	public override IDirectory Directory => FaultProxy<IDirectory>.Create(Inner.Directory, this);

	private sealed class Rule(string operation, string pathPart, int skip, int count, Exception exception)
	{
		public string Operation { get; } = operation;
		public string PathPart { get; } = pathPart;
		public int Skip { get; set; } = skip;
		public int Count { get; set; } = count;
		public Exception Exception { get; } = exception;
	}
}

/// <summary>An <see cref="IFileSystem"/> that is another one, with its parts open to be replaced.</summary>
public abstract class DelegatingFileSystem(IFileSystem inner) : IFileSystem
{
	public virtual IFile File => inner.File;
	public virtual IDirectory Directory => inner.Directory;
	public virtual IFileInfoFactory FileInfo => inner.FileInfo;
	public virtual IFileStreamFactory FileStream => inner.FileStream;
	public virtual IPath Path => inner.Path;
	public virtual IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;
	public virtual IDriveInfoFactory DriveInfo => inner.DriveInfo;
	public virtual IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;
	public virtual IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;
	public virtual IRandomAccess RandomAccess => inner.RandomAccess;
}

/// <summary>Every call goes to the inner object, after the file system had its say; calls that return a stream return a stream that can fail too.</summary>
public class FaultProxy<T> : DispatchProxy
	where T : class
{
	private T _inner = null!;
	private FaultFileSystem _fs = null!;

	public static T Create(T inner, FaultFileSystem fs)
	{
		var proxy = Create<T, FaultProxy<T>>();
		var self = (FaultProxy<T>)(object)proxy;
		self._inner = inner;
		self._fs = fs;
		return proxy;
	}

	protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
	{
		var path = args?.FirstOrDefault() as string ?? "";
		_fs.Check(targetMethod!.Name, path);
		try
		{
			var result = targetMethod.Invoke(_inner, args);
			if (result is FileSystemStream stream && path.Length > 0)
			{
				var wrapped = new FaultStream(stream, path, _fs);
				_fs.Track(wrapped);
				return wrapped;
			}
			return result;
		}
		catch (TargetInvocationException e) when (e.InnerException is not null)
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
			throw;
		}
	}
}

/// <summary>A stream whose writes, flushes and reads can fail, that knows when it was flushed to the device, and that can be abandoned.</summary>
public sealed class FaultStream : FileSystemStream
{
	private readonly FileSystemStream _inner;
	private readonly string _path;
	private readonly FaultFileSystem _fs;

	public FaultStream(FileSystemStream inner, string path, FaultFileSystem fs)
		: base(inner, path, false)
	{
		_inner = inner;
		_path = path;
		_fs = fs;
	}

	public void Abandon()
	{
		try { _inner.Dispose(); }
		catch (IOException) { /* a process that died has no one to tell */ }
	}

	public override void Write(byte[] buffer, int offset, int count)
	{
		_fs.Check("Write", _path);
		if (_fs.Quota is { } quota)
		{
			var room = quota - _fs.VolumeBytes();
			var growth = Math.Max(0, Position + count - Length);
			if (growth > room)
			{
				var fits = (int)Math.Max(0, count - (growth - room));
				_inner.Write(buffer, offset, fits);
				_fs.Faults++;
				throw new IOException("There is not enough space on the disk. (injected)");
			}
		}
		_inner.Write(buffer, offset, count);
	}

	public override void Flush()
	{
		_fs.Check("Flush", _path);
		_inner.Flush();
	}

	public override void Flush(bool flushToDisk)
	{
		_fs.Check("Sync", _path);
		_inner.Flush(flushToDisk);
		if (flushToDisk)
			_fs.Synced(_path, _inner.Length);
	}

	public override void SetLength(long value)
	{
		_fs.Check("SetLength", _path);
		_inner.SetLength(value);
	}

	public override int Read(byte[] buffer, int offset, int count)
	{
		_fs.Check("Read", _path);
		return _inner.Read(buffer, offset, count);
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
			_inner.Dispose();
		base.Dispose(disposing);
	}
}
