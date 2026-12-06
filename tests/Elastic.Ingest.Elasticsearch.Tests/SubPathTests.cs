// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.Text;
using System.Threading;
using Elastic.Ingest.Elasticsearch.Indices;
using Elastic.Transport;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests;

public class SubPathTests
{
	private static readonly ITransport Transport =
		new DistributedTransport<TransportConfiguration>(
			new TransportConfiguration(new SingleNodePool(new Uri("https://localhost:9200/subpath")),
					new InMemoryRequestInvoker(Encoding.UTF8.GetBytes("{\"items\":[{\"create\":{\"status\":201}}]}")))
				{ DisablePings = true, DebugMode = true });

	[Test]
	public void IndexChannelWithFixedIndexNameUsesCorrectUrlAndOperationHeader() =>
		ExecuteAndAssert("/subpath/fixed-index/_bulk", "{\"create\":{}}", "fixed-index");

	[Test]
	public void IndexChannelWithDynamicIndexNameUsesCorrectUrlAndOperationHeader() =>
		ExecuteAndAssert("/subpath/_bulk", "{\"create\":{\"_index\":\"testdocument-2023.07.29\"}}");

	private void ExecuteAndAssert(string expectedUrl, string expectedOperationHeader, string indexName = null)
	{
		ApiCallDetails callDetails = null;
		var wait = new ManualResetEvent(false);

		var options = new IndexChannelOptions<TestDocument>(Transport)
		{
			BufferOptions = new()
			{
				OutboundBufferMaxSize = 1
			},
			ExportResponseCallback = (response, _) =>
			{
				callDetails = response.ApiCallDetails;
				wait.Set();
			},
			TimestampLookup = _ => new DateTimeOffset(2023, 07, 29, 20, 00, 00, TimeSpan.Zero),
		};

		if (indexName is not null)
		{
			options.IndexFormat = indexName;
		}

		using var channel = new IndexChannel<TestDocument>(options);

		channel.TryWrite(new TestDocument());
		wait.WaitOne();

		callDetails.Should().NotBeNull();
		callDetails.Uri.AbsolutePath.Should().Be(expectedUrl);

		var stream = new MemoryStream(callDetails.RequestBodyInBytes);
		var sr = new StreamReader(stream);
		var operation = sr.ReadLine();
		operation.Should().Be(expectedOperationHeader);
	}
}
