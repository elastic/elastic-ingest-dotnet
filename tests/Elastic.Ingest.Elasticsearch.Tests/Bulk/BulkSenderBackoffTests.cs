// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading;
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
	public async Task BackoffWaitsOnTheTimeProviderOfTheOptions() => await RetryWaitsForTheFakeClock(new TimerAwareTimeProvider());

	// A fake timer fires for the time that passes after it was created. When the retry creates its timer after the test advanced the clock, the
	// advance is spent on nothing and the retry waits for ever. Here the timer is created late on purpose; the test has to wait for the timer to
	// exist, as it does for any thread timing, and not for a stretch of wall-clock time. With a delay in its place this one hangs, and the guard
	// of the scenario turns the hang into a failure.
	[Test]
	public async Task BackoffWaitsOnTheTimeProviderOfTheOptionsWhenItsTimerIsCreatedLate() =>
		await RetryWaitsForTheFakeClock(new TimerAwareTimeProvider { BeforeCreateTimer = static () => Thread.Sleep(400) });

	private static async Task RetryWaitsForTheFakeClock(TimerAwareTimeProvider time)
	{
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
		await time.WaitForTimersAsync(1);
		send.IsCompleted.Should().BeFalse("the retry waits for the fake clock, not the wall clock");
		t.Requests.Should().HaveCount(1);

		time.Advance(TimeSpan.FromHours(1));
		var response = await send.WaitAsync(TimeSpan.FromSeconds(20)); // a guard: a lost wake-up fails the test instead of waiting for its timeout
		t.Requests.Should().HaveCount(2);
		response.Items.Should().ContainSingle().Which.Status.Should().Be(201);
	}
}
