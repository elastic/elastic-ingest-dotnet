// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Text;
using System.Threading;
using Elastic.Channels;
using Elastic.Mapping;
using Elastic.Transport;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Components;
using Elastic.Transport.VirtualizedCluster.Rules;

namespace Elastic.Ingest.Elasticsearch.Tests;

public static class TestSetup
{
	private static readonly byte[] EmptyTextResponse = Encoding.UTF8.GetBytes("");

	private static readonly Lazy<ITransport> LazySharedTransport = new(() =>
		Virtual.Elasticsearch
			.Bootstrap(1)
			.ClientCalls(r => r.OnPath("_bulk").SucceedAlways()
				.ReturnResponse(new { items = new[] { new { create = new { status = 201 } } } }))
			.ClientCalls(r => r.OnPath("_reindex").SucceedAlways()
				.ReturnResponse(new { task = "n:1" }))
			.ClientCalls(r => r.OnPath("_tasks").SucceedAlways()
				.ReturnResponse(new { completed = true }))
			.ClientCalls(r => r.OnPath("_delete_by_query").SucceedAlways()
				.ReturnResponse(new { task = "n:1" }))
			.ClientCalls(r => r.OnPath("_cat").SucceedAlways()
				.ReturnByteResponse(EmptyTextResponse, "text/plain"))
			.ClientCalls(r => r.SucceedAlways()
				.ReturnResponse(new { }))
			.StaticNodePool()
			.Settings(s => s.DisablePing().EnableDebugMode())
			.RequestHandler
	);

	public static ITransport SharedTransport => LazySharedTransport.Value;

	/// <summary>The type context a test document is indexed with: one index, <c>testdocument</c>.</summary>
	public static ElasticsearchTypeContext IndexContext<T>(string writeTarget = "testdocument") => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = writeTarget },
		new SearchStrategy(),
		EntityTarget.Index)
	{
		MappedType = typeof(T),
	};

	/// <summary>Options of a channel that writes <typeparamref name="T"/> to a fixed index.</summary>
	public static IngestChannelOptions<T> IndexOptions<T>(ITransport transport, string writeTarget = "testdocument") where T : class =>
		new(transport, IndexContext<T>(writeTarget));

	/// <summary>The type context of a data stream <c>{type}-{dataset}-{namespace}</c>.</summary>
	public static ElasticsearchTypeContext DataStreamContext<T>(string type = "logs", string dataset = "generic", string @namespace = "default") => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { Type = type, Dataset = dataset, Namespace = @namespace },
		new SearchStrategy(),
		EntityTarget.DataStream)
	{
		MappedType = typeof(T),
	};

	public static IngestChannelOptions<TestDocument> IndexOptions(ITransport transport) => IndexOptions<TestDocument>(transport);

	public static ITransport CreateClient(Func<VirtualCluster, VirtualCluster> setup) =>
		setup(Virtual.Elasticsearch.Bootstrap(numberOfNodes: 1).Ping(c => c.SucceedAlways()))
			.StaticNodePool()
			.Settings(s => s.DisablePing().EnableDebugMode())
			.RequestHandler;

	public static ClientCallRule BulkResponse(this ClientCallRule rule, params int[] statusCodes) =>
		rule.Succeeds(TimesHelper.Once).ReturnResponse(BulkResponseBuilder.CreateResponse(statusCodes));

	public class TestSession : IDisposable
	{
		private int _rejections;
		private int _requests;
		private int _responses;
		private int _retries;
		private int _maxRetriesExceeded;

		public TestSession(ITransport transport)
		{
			Transport = transport;
			BufferOptions = new BufferOptions
			{
				ExportMaxConcurrency = 1,
				OutboundBufferMaxSize = 2,
				OutboundBufferMaxLifetime = TimeSpan.FromSeconds(10),
				WaitHandle = WaitHandle,
				ExportMaxRetries = 3,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1),
			};
			ChannelOptions = new IngestChannelOptions<TestDocument>(transport, TestSetup.IndexContext<TestDocument>())
			{
				BootstrapMethod = BootstrapMethod.None,
				BufferOptions = BufferOptions,
#pragma warning disable CS0618
				UseReadOnlyMemory = true,
#pragma warning restore CS0618
				ServerRejectionCallback = (_) => Interlocked.Increment(ref _rejections),
				ExportItemsAttemptCallback = (_, _) => Interlocked.Increment(ref _requests),
				ExportResponseCallback = (_, _) => Interlocked.Increment(ref _responses),
				ExportMaxRetriesCallback = (_) => Interlocked.Increment(ref _maxRetriesExceeded),
				ExportRetryCallback = (_) => Interlocked.Increment(ref _retries),
				ExportExceptionCallback= (e) => LastException = e
			};
			Channel = new IngestChannel<TestDocument>(ChannelOptions);
		}

		public IngestChannel<TestDocument> Channel { get; }

		public ITransport Transport { get; }

		public IngestChannelOptions<TestDocument> ChannelOptions { get; }

		public BufferOptions BufferOptions { get; }

		public CountdownEvent WaitHandle { get; } = new(1);

		public int Rejections => _rejections;
		public int TotalBulkRequests => _requests;
		public int TotalBulkResponses => _responses;
		public int TotalRetries => _retries;
		public int MaxRetriesExceeded => _maxRetriesExceeded;
		public Exception LastException { get; private set; }

		public void Wait()
		{
			WaitHandle.Wait(TimeSpan.FromSeconds(10));
			WaitHandle.Reset();
		}

		public void Dispose()
		{
			Channel?.Dispose();
			WaitHandle?.Dispose();
		}
	}

	public static TestSession CreateTestSession(ITransport transport) => new(transport);

	public static void WriteAndWait(this TestSession session, int events = 1)
	{
		foreach (var _ in Enumerable.Range(0, events))
			session.Channel.TryWrite(new TestDocument { Timestamp = DateTimeOffset.UtcNow });
		session.Wait();
	}
}
