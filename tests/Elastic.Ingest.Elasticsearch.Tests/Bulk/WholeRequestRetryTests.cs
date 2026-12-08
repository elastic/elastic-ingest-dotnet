// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Ingest.Elasticsearch.Indices;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>
/// A whole <c>_bulk</c> request that is answered with an error status. A 429 and a 503 say the request was not processed, so it is sent
/// again; any other status ends the export and reports the documents, because a retry could index them twice.
/// </summary>
public class WholeRequestRetryTests
{
	private static ScriptedResponse Succeeded(CapturedRequest r) => ScriptedResponse.Items(Enumerable.Repeat(201, r.Lines.Length / 2).ToArray());

	private static async Task<(int Requests, int Reported, bool Drained)> RunAsync(int status, int failures, int documents)
	{
		var reported = new ConcurrentBag<TestDocument>();
		var t = new ScriptedTransport((attempt, r) => attempt < failures ? ScriptedResponse.Http(status) : Succeeded(r));
		using var channel = new IngestChannel<TestDocument>(new IngestChannelOptions<TestDocument>(t.Transport, TestSetup.IndexContext<TestDocument>("my-index"))
		{
			BootstrapMethod = BootstrapMethod.None,
			
			DisableDiagnostics = true,
			BufferOptions = new BufferOptions
			{
				OutboundBufferMaxSize = 100,
				ExportMaxConcurrency = 1,
				ExportMaxRetries = 3,
				ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1)
			},
			ExportMaxRetriesCallback = items => { foreach (var i in items) reported.Add(i); }
		});

		for (var i = 0; i < documents; i++)
			(await channel.WaitToWriteAsync(new TestDocument { Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i) })).Should().BeTrue();
		var drained = await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30));
		return (t.Requests.Count, reported.Count, drained);
	}

	[Test]
	[Arguments(429)]
	[Arguments(503)]
	public async Task ARequestThatWasNotProcessedIsSentAgainAndDelivers(int status)
	{
		var (requests, reported, drained) = await RunAsync(status, failures: 2, documents: 5);

		drained.Should().BeTrue();
		requests.Should().Be(3, "two answers of " + status + ", then the request that went through");
		reported.Should().Be(0, "the documents were delivered");
	}

	[Test]
	[Arguments(429)]
	[Arguments(503)]
	public async Task ARequestThatKeepsBeingRefusedIsReportedAfterItsBudget(int status)
	{
		var (requests, reported, drained) = await RunAsync(status, failures: int.MaxValue, documents: 5);

		drained.Should().BeTrue();
		requests.Should().Be(4, "the request and three retries");
		reported.Should().Be(5, "every document of the request is reported once the budget is spent");
	}

	[Test]
	[Arguments(400)]
	[Arguments(500)]
	[Arguments(502)]
	[Arguments(504)]
	public async Task ARequestThatMayHaveBeenProcessedIsReportedAndNotSentAgain(int status)
	{
		var (requests, reported, drained) = await RunAsync(status, failures: int.MaxValue, documents: 5);

		drained.Should().BeTrue();
		requests.Should().Be(1, "a retry could index the documents twice");
		reported.Should().Be(5);
	}
}
