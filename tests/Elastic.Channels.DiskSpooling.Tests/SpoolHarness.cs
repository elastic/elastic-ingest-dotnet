// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Spool;
using Microsoft.Extensions.Time.Testing;

namespace Elastic.Channels.DiskSpooling.Tests;

/// <summary>A spool over a mock file system and a fake clock, and the few things every test does with it.</summary>
public sealed class SpoolHarness
{
	public const string Directory = "/spool";

	public SpoolHarness(MockFileSystem? fileSystem = null, FakeTimeProvider? time = null)
	{
		Fs = fileSystem ?? new MockFileSystem();
		Faulty = new FaultFileSystem(Fs);
		Time = time ?? new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
	}

	public MockFileSystem Fs { get; }

	/// <summary>What the spool sees: <see cref="Fs"/> with faults that can be switched on.</summary>
	public FaultFileSystem Faulty { get; }

	public FakeTimeProvider Time { get; }
	public List<SpoolRecordEnd> Ended { get; } = [];

	public DiskSpoolOptions Options(Action<DiskSpoolOptions>? configure = null)
	{
		var options = new DiskSpoolOptions
		{
			Directory = Directory,
			FileSystem = Faulty,
			TimeProvider = Time,
			SegmentMaxBytes = 4096,
			MaxBytes = 64 * 1024,
			Durability = SpoolDurability.FsyncPerBatch,
			CheckpointInterval = TimeSpan.Zero,
			RecordEnded = Ended.Add,
			// the existing tests read their batches back from disk; the hot cache has tests of its own
			HotCacheMaxBytes = 0
		};
		configure?.Invoke(options);
		return options;
	}

	/// <summary>A new spool on the directory, recovered. Starting one after another is a restart.</summary>
	public async Task<DiskSpool> StartAsync(Action<DiskSpoolOptions>? configure = null)
	{
		var spool = new DiskSpool(Options(configure));
		await spool.RecoverAsync(CancellationToken.None);
		return spool;
	}

	public static RecordBatch Batch(params string[] records)
	{
		var ends = new int[records.Length];
		var bytes = new List<byte>();
		for (var i = 0; i < records.Length; i++)
		{
			bytes.AddRange(Encoding.UTF8.GetBytes(records[i]));
			ends[i] = bytes.Count;
		}
		return new RecordBatch(new ReadOnlySequence<byte>(bytes.ToArray()), ends);
	}

	public static string[] Records(RecordBatch batch) =>
		Enumerable.Range(0, batch.Count).Select(i => Encoding.UTF8.GetString(BuffersExtensions.ToArray(batch.Record(i)))).ToArray();

	public static RecordResult[] All(int count, RecordResult result) => Enumerable.Range(0, count).Select(_ => result).ToArray();

	/// <summary>The sum of every file under the directory: what <c>MaxBytes</c> limits.</summary>
	public long BytesOnDisk() =>
		Fs.AllFiles.Where(f => Fs.Path.GetFullPath(f).Replace('\\', '/').StartsWith(Fs.Path.GetFullPath(Directory).Replace('\\', '/'), StringComparison.Ordinal)).Sum(f => Fs.FileInfo.New(f).Length);

	public IEnumerable<string> SegmentFiles() =>
		Fs.AllFiles.Where(f => f.EndsWith(".seg", StringComparison.Ordinal) && f.Replace('\\', '/').Contains("/segments/", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal);

	/// <summary>Leases every batch that is there, ends them as done, and returns what they held.</summary>
	public static async Task<List<string>> DrainAsync(DiskSpool spool, int max = 1000)
	{
		var all = new List<string>();
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
		try
		{
			for (var i = 0; i < max; i++)
			{
				var lease = await spool.LeaseAsync(cts.Token);
				if (lease is null)
					break;
				all.AddRange(Records(lease.Batch));
				spool.Complete(lease, All(lease.Batch.Count, RecordResult.Done), false);
				lease.Batch.Dispose();
			}
		}
		catch (OperationCanceledException)
		{
			// nothing more is waiting
		}
		return all;
	}
}
