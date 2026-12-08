// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>Disposing a channel is not a flush, and what it loses is reported.</summary>
public class ChannelDisposeTests
{
	[Test]
	public async Task ADisposedChannelReportsTheItemsThatDidNotReachAnEnd()
	{
		var abandoned = new List<long>();
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var options = ScriptedChannel.Opts(inbound: 100, outbound: 5, concurrency: 1, lifetime: TimeSpan.FromHours(1),
			configure: o => o.ItemsAbandonedCallback = abandoned.Add);
		var channel = new ScriptedChannel(options, async (_, _, ct) =>
		{
			// an export that never ends: its items are in flight when the channel is disposed
			await release.Task.WaitAsync(ct).ConfigureAwait(false);
			return new Response();
		});

		for (var i = 0; i < 12; i++)
			channel.TryWrite(new Item(i)).Should().BeTrue();

		// the dispose waits up to one backoff (a millisecond here) for the export, then ends it
		await Task.Run(channel.Dispose).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		release.TrySetResult(true);

		abandoned.Should().ContainSingle().Which.Should().Be(12, "every item was accepted and none reached an end");
	}

	[Test]
	public async Task ADrainedChannelReportsNothingWhenItIsDisposed()
	{
		var abandoned = new List<long>();
		var options = ScriptedChannel.Opts(configure: o => o.ItemsAbandonedCallback = abandoned.Add);
		var channel = new ScriptedChannel(options);

		for (var i = 0; i < 7; i++)
			channel.TryWrite(new Item(i)).Should().BeTrue();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask().ConfigureAwait(false)).Should().BeTrue();
		channel.Dispose();

		abandoned.Should().BeEmpty();
	}
}
