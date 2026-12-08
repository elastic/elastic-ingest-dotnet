// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

public sealed class Doc(int id)
{
	public int Id { get; } = id;
}

public sealed class BulkAnswer
{
	public Dictionary<int, int> StatusById { get; init; } = [];
}

public sealed class BulkItem
{
	public int Id { get; init; }
	public int Status { get; init; }
}

public sealed class BulkOptions : ResponseItemsChannelOptionsBase<Doc, BulkAnswer, BulkItem>;

/// <summary>
/// A bulk like channel: the server answers per document. A status of 429 is retried, 400 is rejected, anything else is stored.
/// </summary>
public sealed class BulkChannel : ResponseItemsBufferedChannelBase<BulkOptions, Doc, BulkAnswer, BulkItem>
{
	private readonly Func<int, int> _statusOf;

	public BulkChannel(BulkOptions options, Func<int, int> statusOf) : base(options) => _statusOf = statusOf;

	protected override Task<BulkAnswer> ExportAsync(ArraySegment<Doc> buffer, CancellationToken ctx = default) =>
		Task.FromResult(new BulkAnswer { StatusById = buffer.ToDictionary(d => d.Id, d => _statusOf(d.Id)) });

	protected override bool Retry(BulkAnswer response) => true;

	protected override bool RetryAllItems(BulkAnswer response) => false;

	protected override List<(Doc, BulkItem)> Zip(BulkAnswer response, IReadOnlyCollection<Doc> page) =>
		page.Select(d => (d, new BulkItem { Id = d.Id, Status = response.StatusById[d.Id] })).ToList();

	protected override bool RetryEvent((Doc, BulkItem) item) => item.Item2.Status == 429;

	protected override bool RejectEvent((Doc, BulkItem) item) => item.Item2.Status == 400;

	protected override ArraySegment<Doc> RetryBuffer(BulkAnswer response, ArraySegment<Doc> currentBuffer, Elastic.Channels.Buffers.IWriteTrackingBuffer statistics) =>
		base.RetryBuffer(response, currentBuffer, statistics);

	public static BulkOptions Opts(Action<BulkOptions>? configure = null)
	{
		var o = new BulkOptions
		{
			DisableDiagnostics = true,
			BufferOptions = new BufferOptions
			{
				InboundBufferMaxSize = 100,
				OutboundBufferMaxSize = 10,
				ExportMaxConcurrency = 1,
				ExportMaxRetries = 2,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
				OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(20)
			}
		};
		configure?.Invoke(o);
		return o;
	}
}
