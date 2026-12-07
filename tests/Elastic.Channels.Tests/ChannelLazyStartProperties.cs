// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Channels.Diagnostics;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The NotStarted state of <c>docs/architecture/channel-lifecycle.md</c>: the loops start with the first write, not with the constructor.</summary>
public class ChannelLazyStartProperties
{
	private static NoopBufferedChannel Channel(Action? started = null, TimeSpan? backoff = null) =>
		new(new NoopBufferedChannel.NoopChannelOptions
		{
			BufferOptions = new BufferOptions
			{
				OutboundBufferMaxSize = 5,
				ExportBackoffPeriod = _ => backoff ?? TimeSpan.FromMilliseconds(10)
			},
			OutboundChannelStartedCallback = started
		});

	private static IEnumerable<NoopBufferedChannel.NoopEvent> Events(int n) => Enumerable.Range(0, n).Select(i => new NoopBufferedChannel.NoopEvent { Id = i });

	[Test]
	public async Task AChannelThatIsOnlyPulledFromStartsNoLoops()
	{
		using var channel = Channel();
		channel.LoopsStarted.Should().BeFalse();
		(await channel.IngestAllAsync(Events(50))).Read.Should().Be(50);
		(await channel.IngestAllAsync(Events(50).ToAsyncEnumerable())).Read.Should().Be(50);
		channel.LoopsStarted.Should().BeFalse();
		channel.OutboundStarted.Should().BeFalse();
	}

	[Test]
	public async Task TheFirstWriteStartsTheLoopsOnceWhoeverWritesFirst()
	{
		await Gen.Int[1, 12].SampleAsync(async writers =>
		{
			var started = 0;
			using var channel = Channel(() => Interlocked.Increment(ref started));
			await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(() => channel.TryWrite(new NoopBufferedChannel.NoopEvent { Id = i }))));
			(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
			channel.LoopsStarted.Should().BeTrue();
			started.Should().Be(1);
			channel.ExportedBuffers.Should().BeGreaterThan(0);
		}, iter: 30);
	}

	[Test]
	public async Task AChannelThatWasNeverWrittenToDrainsAtOnce()
	{
		using var channel = Channel();
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
		channel.LoopsStarted.Should().BeFalse();
	}

	[Test]
	public async Task AChannelCompletedBeforeTheFirstWriteRefusesItAndStartsNothing()
	{
		using var channel = Channel();
		channel.TryComplete().Should().BeTrue();
		channel.TryWrite(new NoopBufferedChannel.NoopEvent()).Should().BeFalse();
		(await channel.WaitToWriteAsync(new NoopBufferedChannel.NoopEvent())).Should().BeFalse();
		channel.LoopsStarted.Should().BeFalse();
	}

	[Test]
	public void DisposingAChannelThatNeverStartedDoesNotWaitForTheLoopsToEnd()
	{
		var channel = Channel(backoff: TimeSpan.FromSeconds(30));
		var watch = Stopwatch.StartNew();
		channel.Dispose();
		watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
		channel.TryWrite(new NoopBufferedChannel.NoopEvent()).Should().BeFalse();
		channel.LoopsStarted.Should().BeFalse("a disposed channel is not started by a late write");
	}

	[Test]
	public async Task EveryWriteEntryPointStartsTheLoops()
	{
		var writes = new Func<NoopBufferedChannel, Task>[]
		{
			c => Task.FromResult(c.TryWrite(new NoopBufferedChannel.NoopEvent())),
			c => c.WaitToWriteAsync(new NoopBufferedChannel.NoopEvent()),
			c => c.WaitToWriteAsync(CancellationToken.None).AsTask(),
			c => Task.FromResult(c.TryWriteMany(Events(3))),
			c => c.WaitToWriteManyAsync(Events(3))
		};
		foreach (var write in writes)
		{
			using var channel = Channel();
			await write(channel);
			channel.LoopsStarted.Should().BeTrue();
		}
	}
}
