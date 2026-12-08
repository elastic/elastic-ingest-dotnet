// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>The body a channel sends is the same bytes whichever way it is serialized: into a pooled buffer (the default), or streamed through a custom writer.</summary>
public class ChannelBodyProperties
{
	private sealed class StreamingWriter : IElasticsearchEventWriter<TestDocument>
	{
		public Action<System.Buffers.ArrayBufferWriter<byte>, TestDocument>? WriteToArrayBuffer { get; set; }

		public Func<Stream, TestDocument, CancellationToken, Task>? WriteToStreamAsync { get; set; }
	}

	private static IngestChannel<TestDocument> Channel(ScriptedTransport t, bool streaming, bool readOnlyMemory, int[]? streamed = null)
	{
		var options = new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = 1_000, OutboundBufferMaxBytes = null }
		};
		if (streaming)
			options.EventWriter = new StreamingWriter
			{
				WriteToStreamAsync = (stream, e, ct) =>
				{
					_ = Interlocked.Increment(ref streamed![0]);
					return JsonSerializer.SerializeAsync(stream, e, options.SerializerOptions, ct);
				}
			};
#pragma warning disable CS0618
		options.UseReadOnlyMemory = readOnlyMemory;
#pragma warning restore CS0618
		return new IngestChannel<TestDocument>(options);
	}

	[Test]
	public async Task ThePooledBodyIsTheStreamedBody()
	{
		await Gen.Int[0, 60].Array[0, 40].SampleAsync(async seconds =>
		{
			var docs = seconds.Select(s => new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(s) }).ToArray();

			var pooledT = ScriptedTransport.AlwaysSucceeds();
			using (var pooled = Channel(pooledT, streaming: false, readOnlyMemory: false))
				_ = await pooled.DirectWriteAsync(docs);

			var readOnlyT = ScriptedTransport.AlwaysSucceeds();
			using (var readOnly = Channel(readOnlyT, streaming: false, readOnlyMemory: true))
				_ = await readOnly.DirectWriteAsync(docs);

			var streamedT = ScriptedTransport.AlwaysSucceeds();
			var streamedCount = new int[1];
			using (var streamed = Channel(streamedT, streaming: true, readOnlyMemory: false, streamedCount))
				_ = await streamed.DirectWriteAsync(docs);

			// the transport may write a streamed body more than once (debug mode captures it), so at least once per document
			Volatile.Read(ref streamedCount[0]).Should().BeGreaterThanOrEqualTo(docs.Length, "a custom stream writer is the one that writes");
			pooledT.Requests.Single().BodyText.Should().Be(streamedT.Requests.Single().BodyText);
			readOnlyT.Requests.Single().BodyText.Should().Be(streamedT.Requests.Single().BodyText);
			pooledT.Requests.Single().PathAndQuery.Should().Be(streamedT.Requests.Single().PathAndQuery);
		}, iter: 80);
	}
}
