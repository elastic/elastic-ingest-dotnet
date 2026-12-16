// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Buffers;
using System.Text;
using Elastic.Channels.DiskSpooling;
using Elastic.Channels.Spool;

namespace Elastic.Ingest.Elasticsearch.Benchmarks;

/// <summary>
/// What a durable batch costs: one append (one write, and a sync by the durability mode), and the cycle of an append, a lease that reads the batch back and its end,
/// which is what a channel does per batch. A batch is 1000 records of 200 bytes. The spool runs on the real file system in a directory under the temp path.
/// </summary>
public class DiskSpoolBenchmarks
{
	private const int Records = 1000;
	private const int RecordBytes = 200;

	private byte[] _body = [];
	private int[] _ends = [];
	private string _directory = "";
	private DiskSpool _spool = null!;

	[ParamsAllValues]
	public SpoolDurability Durability { get; set; }

	[GlobalSetup]
	public void Setup()
	{
		_body = Encoding.UTF8.GetBytes(new string('x', Records * RecordBytes));
		_ends = Enumerable.Range(1, Records).Select(i => i * RecordBytes).ToArray();
		_directory = Path.Combine(Path.GetTempPath(), "spool-bench-" + Guid.NewGuid().ToString("N"));
		_spool = DiskSpool.Open(new DiskSpoolOptions
		{
			Directory = _directory,
			Durability = Durability,
			DeadLetterOn = DeadLetterReason.None,
			FullMode = SpoolFullMode.DropOldest,
			MaxBytes = 1L << 30
		});
	}

	[GlobalCleanup]
	public void Cleanup()
	{
		_spool.Dispose();
		Directory.Delete(_directory, true);
	}

	private RecordBatch Batch() => new(new ReadOnlySequence<byte>(_body), _ends);

	/// <summary>One batch written, as the channel does at a flush.</summary>
	[Benchmark]
	public async Task<SpoolAppend> Append() => await _spool.AppendAsync(Batch(), CancellationToken.None);

	/// <summary>A batch written, read back and ended: the whole life of a batch on disk.</summary>
	[Benchmark]
	public async Task AppendLeaseComplete()
	{
		_ = await _spool.AppendAsync(Batch(), CancellationToken.None);
		var lease = (await _spool.LeaseAsync(CancellationToken.None))!;
		var results = new RecordResult[lease.Batch.Count];
		Array.Fill(results, RecordResult.Done);
		_spool.Complete(lease, results, false);
		lease.Batch.Dispose();
	}
}
