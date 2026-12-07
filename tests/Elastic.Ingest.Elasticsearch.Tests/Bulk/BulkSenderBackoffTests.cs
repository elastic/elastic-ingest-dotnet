// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Bulk;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

public class BulkSenderBackoffTests
{
	[Test]
	public void DefaultBackoffIsTheChannelsBackoff()
	{
		var channel = new Elastic.Channels.BufferOptions().ExportBackoffPeriod;
		for (var n = 0; n < 5; n++)
			BulkRetryPolicy.Default.Backoff(n).Should().Be(channel(n));
	}

	[Test]
	public async Task BackoffWaitsOnTheTimeProviderOfTheOptions()
	{
		var time = new FakeTimeProvider();
		var t = new ScriptedTransport((attempt, _) => attempt == 0 ? ScriptedResponse.Items(503) : ScriptedResponse.Items(201));
		var sender = new BulkSender<Doc, Doc>(new BulkSenderOptions<Doc, Doc>
		{
			Transport = t.Transport,
			BodyTypeInfo = BulkTestContext.Default.Doc,
			Action = static d => BulkAction.Index(d.Id),
			Body = static d => d,
			Retry = BulkRetryPolicy.Default with { Backoff = static _ => TimeSpan.FromHours(1) },
			TimeProvider = time
		});

		var send = sender.SendAsync(new[] { new Doc("a", "n", 1) });
		await Task.Delay(200);
		send.IsCompleted.Should().BeFalse("the retry waits for the fake clock, not the wall clock");
		t.Requests.Should().HaveCount(1);

		time.Advance(TimeSpan.FromHours(1));
		var response = await send;
		t.Requests.Should().HaveCount(2);
		response.Items.Should().ContainSingle().Which.Status.Should().Be(201);
	}
}
