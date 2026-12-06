// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// An export serializes its whole batch before it first waits for the server, and that work must overlap between the exports of a
/// channel: the export concurrency is also the number of batches that are serialized at the same time.
/// </summary>
public class ExportConcurrencyTests
{
	[Test]
	public async Task TheSynchronousPartOfTwoExportsRunsAtTheSameTime()
	{
		// both exports must be inside their synchronous part at once for the barrier to open. When the outbound loop runs an export
		// to its first wait before it starts the next, the first one blocks the loop and the barrier times out.
		using var barrier = new Barrier(2);
		var opened = new ConcurrentQueue<bool>();
		using var channel = new ScriptedChannel(ScriptedChannel.Opts(inbound: 100, outbound: 5, concurrency: 2), (_, _, ctx) =>
		{
			opened.Enqueue(barrier.SignalAndWait(TimeSpan.FromSeconds(10), ctx));
			return Task.FromResult(new Response());
		});

		for (var i = 0; i < 10; i++)
			channel.TryWrite(new Item(i)).Should().BeTrue();

		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
		opened.ToArray().Should().Equal([true, true], "both exports were in their synchronous part together");
	}
}
