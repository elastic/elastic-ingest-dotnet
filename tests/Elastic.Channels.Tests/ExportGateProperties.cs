// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>The export gate of <c>docs/architecture/channel-lifecycle.md</c>: how many exports run at the same time.</summary>
public class ExportGateProperties
{
	/// <summary>
	/// However many buffers there are and whatever the concurrency, no more than the concurrency of exports run at once, and when there are enough buffers
	/// that many do. Each export waits until the number that can run together are running, so a gate that is too loose shows as too many, and one that is
	/// too tight as exports that never meet.
	/// </summary>
	[Test]
	public async Task NoMoreThanTheConcurrencyRunAtOnceAndThatManyDoWhenThereIsWork()
	{
		await Gen.Select(Gen.Int[1, 5], Gen.Int[1, 20]).SampleAsync(async x =>
		{
			var (concurrency, buffers) = x;
			var together = Math.Min(concurrency, buffers);
			var running = 0;
			var highest = 0;
			var met = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = new ScriptedChannel(ScriptedChannel.Opts(inbound: 100, outbound: 1, concurrency: concurrency, maxRetries: 0), async (_, _, ct) =>
			{
				var now = Interlocked.Increment(ref running);
				int seen;
				while ((seen = Volatile.Read(ref highest)) < now && Interlocked.CompareExchange(ref highest, now, seen) != seen) { }
				if (now >= together)
					_ = met.TrySetResult(true);
				try
				{
					// hold until as many run together as can; the last exports have nobody to wait for once the gate was met
					_ = await Task.WhenAny(met.Task, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false);
					await Task.Yield();
					return new Response();
				}
				finally
				{
					_ = Interlocked.Decrement(ref running);
				}
			});
			for (var i = 0; i < buffers; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			met.Task.IsCompleted.Should().BeTrue($"{together} exports ran at the same time");
			highest.Should().Be(together, "no more than the concurrency, and as many as there was work for");
			channel.Calls.SelectMany(c => c.Ids).Count().Should().Be(buffers);
		}, iter: 40);
	}
}
