// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// Faults injected at random into a channel that exports in parallel: an item the server asks to retry, a request that throws (which
/// takes every item of its batch with it), at any attempt, under any concurrency, batch size and retry budget, with or without retrying
/// an exception. The oracle is not the channel's own diagnostics but what the scripted export saw: every item that was accepted ends
/// exactly once, delivered by an export that did not ask to retry it or reported as exhausted, and never sooner than its budget unless
/// an exception that is not retried ended it.
/// </summary>
[NotInParallel]
public class ChannelFaultModelTests
{
	public enum Fault { Ok, RetryItem, Throw }

	private sealed record Scenario(int Items, int Inbound, int Outbound, int Concurrency, int MaxRetries, bool RetryOnException, Fault[][] Plan, bool[] Yield);

	private static Gen<Scenario> Scenarios =>
		from items in Gen.Int[0, 60]
		from inbound in Gen.Int[5, 60]
		from outbound in Gen.Int[1, 12]
		from concurrency in Gen.Int[1, 4]
		from maxRetries in Gen.Int[0, 3]
		from retryOnException in Gen.Bool
		// most attempts succeed, so a scenario still delivers something
		from plan in Gen.Frequency((6, Gen.Const(Fault.Ok)), (3, Gen.Const(Fault.RetryItem)), (1, Gen.Const(Fault.Throw))).Array[maxRetries + 2].Array[Math.Max(items, 1)]
		from yield in Gen.Bool.Array[16]
		select new Scenario(items, inbound, outbound, concurrency, maxRetries, retryOnException, plan, yield);

	[Test]
	public async Task EveryAcceptedItemEndsOnceWhateverFaultsTheExportsHave()
	{
		await Scenarios.SampleAsync(async s =>
		{
			var exhausted = new ConcurrentQueue<int>();
			var outcomes = new ConcurrentDictionary<int, List<Fault>>();
			var calls = 0;
			var options = ScriptedChannel.Opts(s.Inbound, s.Outbound, s.Concurrency, s.MaxRetries, lifetime: TimeSpan.FromHours(1), configure: o =>
			{
				o.ExportMaxRetriesCallback = items => { foreach (var i in items) exhausted.Enqueue(i.Id); };
				o.BufferOptions.ExportRetryOnException = _ => s.RetryOnException;
			});
			using var channel = new ScriptedChannel(options, async (_, buffer, _) =>
			{
				if (s.Yield[System.Threading.Interlocked.Increment(ref calls) % s.Yield.Length])
					await Task.Yield();
				var planned = buffer.Select(i =>
				{
					var seen = outcomes.GetOrAdd(i.Id, _ => []);
					lock (seen) return (item: i, fault: s.Plan[i.Id][Math.Min(seen.Count, s.MaxRetries + 1)], seen);
				}).ToArray();
				var throws = planned.Any(p => p.fault == Fault.Throw);
				foreach (var (_, fault, seen) in planned)
					lock (seen) seen.Add(throws ? Fault.Throw : fault);
				if (throws)
					throw new InvalidOperationException("scripted");
				return new Response { Retry = planned.Where(p => p.fault == Fault.RetryItem).Select(p => p.item.Id).ToHashSet() };
			});

			for (var i = 0; i < s.Items; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			var drained = await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(30)).AsTask()).ConfigureAwait(false);

			drained.Should().BeTrue();
			channel.InflightEvents.Should().Be(0);
			channel.InflightExportOperations.Should().Be(0);
			var endedAsExhausted = exhausted.GroupBy(i => i).ToDictionary(g => g.Key, g => g.Count());
			outcomes.Keys.OrderBy(i => i).Should().Equal(Enumerable.Range(0, s.Items), "every accepted item was exported at least once");
			foreach (var (id, seen) in outcomes)
			{
				var last = seen[^1];
				seen.Count.Should().BeLessThanOrEqualTo(s.MaxRetries + 1, $"item {id} stays within its budget");
				seen.Take(seen.Count - 1).Should().NotContain(Fault.Ok, $"item {id} is not exported again after it was delivered");
				endedAsExhausted.GetValueOrDefault(id).Should().Be(last == Fault.Ok ? 0 : 1,
					$"item {id} ended as {last} after {seen.Count} attempts: delivered, or reported exhausted exactly once");
				if (last != Fault.Ok)
				{
					var endedByExceptionThatIsNotRetried = last == Fault.Throw && !s.RetryOnException;
					(seen.Count == s.MaxRetries + 1 || endedByExceptionThatIsNotRetried).Should().BeTrue(
						$"item {id} was given up on after {seen.Count} attempts, with a budget of {s.MaxRetries + 1}, last outcome {last}");
				}
			}
		}, iter: 150);
	}
}
