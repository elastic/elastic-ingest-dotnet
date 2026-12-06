// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// Properties of <see cref="AdaptiveConcurrency"/>, written from <c>docs/architecture/adaptive-concurrency.md</c>: the rule on its own, over generated
/// settings and sequences of observations, and the channel that applies it, against a model that folds the same observations.
/// </summary>
public class AdaptiveConcurrencyProperties
{
	private sealed record Settings(int Min, int Ceiling, double Factor, int IncreaseAfter, TimeSpan Cooldown);

	private static readonly Gen<Settings> SettingsGen =
		Gen.Select(Gen.Int[1, 4], Gen.Int[0, 6], Gen.OneOf(0.25, 0.5, 0.75), Gen.Int[1, 5], Gen.Int[0, 2000])
			.Select(x => new Settings(x.Item1, x.Item1 + x.Item2, x.Item3, x.Item4, TimeSpan.FromMilliseconds(x.Item5)));

	/// <summary>An observation, and the time that passed since the one before.</summary>
	private static readonly Gen<(bool PushedBack, int Millis)> Steps = Gen.Select(Gen.Bool, Gen.Int[0, 1500]);

	private static AdaptiveState Step(AdaptiveState s, bool pushedBack, TimeSpan now, Settings c) =>
		AdaptiveRule.Next(s, pushedBack, now, c.Min, c.Ceiling, c.Factor, c.IncreaseAfter, c.Cooldown);

	private static int Lowered(int target, Settings c) => Math.Max(c.Min, (int)(target * c.Factor));

	/// <summary>
	/// Invariants 1 to 4 of the specification, after every observation of a generated sequence: the target stays between the minimum and the ceiling,
	/// a push back never raises it and a clean export never lowers it, decreases are a cooldown apart and go to the value the rule gives, and an increase
	/// is by one and exactly on the observation that completes the streak.
	/// </summary>
	[Test]
	public void TheTargetFollowsTheRuleOfTheSpecificationWhateverTheObservations()
	{
		Gen.Select(SettingsGen, Steps.Array[1, 80]).Sample(x =>
		{
			var (c, steps) = x;
			var state = new AdaptiveState(c.Ceiling, 0, null);
			var now = TimeSpan.Zero;
			TimeSpan? lastDecreaseSeen = null;

			foreach (var (pushedBack, millis) in steps)
			{
				now += TimeSpan.FromMilliseconds(millis);
				var next = Step(state, pushedBack, now, c);

				next.Target.Should().BeInRange(c.Min, c.Ceiling, "invariant 1");
				if (pushedBack)
				{
					next.Target.Should().BeLessThanOrEqualTo(state.Target, "a push back never raises the target");
					next.CleanStreak.Should().Be(0, "a push back ends the streak");
					var inCooldown = state.LastDecrease is { } last && now - last < c.Cooldown;
					if (inCooldown)
					{
						next.Target.Should().Be(state.Target, "inside the cooldown the target does not move");
						next.LastDecrease.Should().Be(state.LastDecrease);
					}
					else
					{
						next.Target.Should().Be(Lowered(state.Target, c));
						next.LastDecrease.Should().Be(now);
						if (lastDecreaseSeen is { } before && next.Target < state.Target)
							(now - before).Should().BeGreaterThanOrEqualTo(c.Cooldown, "invariant 3: two decreases are a cooldown apart");
						lastDecreaseSeen = now;
					}
				}
				else
				{
					next.Target.Should().BeGreaterThanOrEqualTo(state.Target, "a clean export never lowers the target");
					next.LastDecrease.Should().Be(state.LastDecrease);
					if (state.CleanStreak + 1 >= c.IncreaseAfter)
					{
						next.Target.Should().Be(Math.Min(c.Ceiling, state.Target + 1), "the completed streak raises the target by one");
						next.CleanStreak.Should().Be(0);
					}
					else
					{
						next.Target.Should().Be(state.Target, "an incomplete streak changes nothing but the count");
						next.CleanStreak.Should().Be(state.CleanStreak + 1);
					}
				}
				state = next;
			}
		}, iter: 2000);
	}

	/// <summary>Invariant 5, from any state the rule can reach: clean exports for long enough end at the ceiling, and push backs spaced by the cooldown end at the minimum.</summary>
	[Test]
	public void SustainedCleanExportsReachTheCeilingAndSustainedPushBacksTheMinimum()
	{
		Gen.Select(SettingsGen, Steps.Array[0, 40]).Sample(x =>
		{
			var (c, steps) = x;
			var state = new AdaptiveState(c.Ceiling, 0, null);
			var now = TimeSpan.Zero;
			foreach (var (pushedBack, millis) in steps)
			{
				now += TimeSpan.FromMilliseconds(millis);
				state = Step(state, pushedBack, now, c);
			}

			var up = state;
			for (var i = 0; i < c.IncreaseAfter * (c.Ceiling - c.Min + 1); i++)
				up = Step(up, false, now, c);
			up.Target.Should().Be(c.Ceiling);

			var down = state;
			var at = now;
			for (var i = 0; i < c.Ceiling + 1; i++)
			{
				at += c.Cooldown;
				down = Step(down, true, at, c);
			}
			down.Target.Should().Be(c.Min);
		}, iter: 1000);
	}

	private static ScriptedOptions Adaptive(Settings c, FakeTimeProvider time, int outbound = 1) =>
		ScriptedChannel.Opts(inbound: 100, outbound: outbound, concurrency: c.Ceiling, maxRetries: 0, lifetime: TimeSpan.FromHours(1), time: time, configure: o =>
			o.BufferOptions.AdaptiveConcurrency = new AdaptiveConcurrency
			{
				Min = c.Min, DecreaseFactor = c.Factor, IncreaseAfter = c.IncreaseAfter, DecreaseCooldown = c.Cooldown
			});

	/// <summary>
	/// A channel that is fed one export at a time, each of which throws (a push back) or returns (clean), ends with the target that folding the same
	/// observations through the rule gives, and every export saw the target the model had before it.
	/// </summary>
	[Test]
	public async Task TheChannelAppliesTheRuleToWhatItsExportsDo()
	{
		await Gen.Select(SettingsGen, Steps.Array[1, 25]).SampleAsync(async x =>
		{
			var (c, steps) = x;
			var time = new FakeTimeProvider();
			var seen = new ConcurrentQueue<int>();
			ScriptedChannel? channel = null;
			var call = 0;
			channel = new ScriptedChannel(Adaptive(c, time), (n, _, _) =>
			{
				seen.Enqueue(channel!.ExportConcurrencyTarget);
				var (pushedBack, millis) = steps[Interlocked.Increment(ref call) - 1];
				// a push back is an export that throws or one whose response asks for a retry
				if (!pushedBack)
					return Task.FromResult(new Response());
				return millis % 2 == 0 ? Task.FromException<Response>(new InvalidOperationException("scripted")) : Task.FromResult(new Response { RetryWhole = true });
			});
			using var owned = channel;

			var model = new AdaptiveState(c.Ceiling, 0, null);
			var expected = new List<int>();
			var now = TimeSpan.Zero;
			for (var i = 0; i < steps.Length; i++)
			{
				time.Advance(TimeSpan.FromMilliseconds(steps[i].Millis));
				now += TimeSpan.FromMilliseconds(steps[i].Millis);
				expected.Add(model.Target);
				model = Step(model, steps[i].PushedBack, now, c);

				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
				// the export has run and its observation is in: the in flight count drops after the observation is taken
				var deadline = DateTime.UtcNow.AddSeconds(20);
				while ((Volatile.Read(ref call) <= i || channel.InflightExportOperations > 0) && DateTime.UtcNow < deadline)
					await Task.Delay(1).ConfigureAwait(false);
			}

			seen.ToArray().Should().Equal(expected, "each export started with the target the model had");
			channel.ExportConcurrencyTarget.Should().Be(model.Target);
		}, iter: 40);
	}

	/// <summary>
	/// Invariant 7. While exports run and the loop waits for the next buffer, one of them pushes back and lowers the target. No export starts after that
	/// while as many as the target run: the ones that were running keep going, and the next ones wait until enough of them are done.
	/// </summary>
	[Test]
	public async Task NoExportStartsWhileAsManyAsTheTargetAreRunning()
	{
		await Gen.Select(Gen.Int[2, 6], Gen.Int[4, 12]).SampleAsync(async x =>
		{
			var (ceiling, more) = x;
			var c = new Settings(1, ceiling, 0.5, 1_000_000, TimeSpan.Zero);
			var time = new FakeTimeProvider();
			var release = new SemaphoreSlim(0);
			var push = new SemaphoreSlim(0);
			var running = 0;
			var started = 0;
			var violations = new ConcurrentQueue<string>();
			ScriptedChannel? channel = null;
			channel = new ScriptedChannel(Adaptive(c, time), async (_, buffer, ct) =>
			{
				var id = buffer[0].Id;
				var now = Interlocked.Increment(ref running);
				_ = Interlocked.Increment(ref started);
				try
				{
					if (id >= ceiling - 1 && now > channel!.ExportConcurrencyTarget)
						violations.Enqueue($"item {id} started with {now} running and a target of {channel.ExportConcurrencyTarget}");
					if (id == 0)
					{
						// the one that pushes back, once it is told to, while the others are still running
						await push.WaitAsync(ct).ConfigureAwait(false);
						throw new InvalidOperationException("scripted push back");
					}
					if (id < ceiling - 1)
						await release.WaitAsync(ct).ConfigureAwait(false);
					else
						await Task.Yield();
					return new Response();
				}
				finally
				{
					_ = Interlocked.Decrement(ref running);
				}
			});
			using var owned = channel;

			// ceiling - 1 exports run and are held, so the loop is idle, waiting for a buffer
			for (var i = 0; i < ceiling - 1; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			var deadline = DateTime.UtcNow.AddSeconds(20);
			while (Volatile.Read(ref started) < ceiling - 1 && DateTime.UtcNow < deadline)
				await Task.Delay(1).ConfigureAwait(false);

			// the first of them pushes back: the target goes down while the rest run
			push.Release();
			while (channel.ExportConcurrencyTarget == ceiling && DateTime.UtcNow < deadline)
				await Task.Delay(1).ConfigureAwait(false);
			channel.ExportConcurrencyTarget.Should().BeLessThan(ceiling, "the push back lowered the target");

			for (var i = 0; i < more; i++)
				(await channel.WaitToWriteAsync(new Item(ceiling - 1 + i)).ConfigureAwait(false)).Should().BeTrue();
			// let the held exports go, one at a time, while the rest start
			for (var i = 0; i < ceiling - 2; i++)
			{
				release.Release();
				await Task.Delay(2).ConfigureAwait(false);
			}
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			violations.Should().BeEmpty();
			channel.Calls.SelectMany(call => call.Ids).Count().Should().Be(ceiling - 1 + more, "every item was exported once");
		}, iter: 25);
	}

	/// <summary>The settings are checked when the channel is created.</summary>
	[Test]
	public void SettingsThatMakeNoSenseAreRefusedWhenTheChannelIsCreated()
	{
		var time = new FakeTimeProvider();
		var good = new Settings(1, 4, 0.5, 5, TimeSpan.FromSeconds(1));
		foreach (var bad in new[]
		{
			good with { Min = 0 }, good with { Min = 5 }, good with { Factor = 0 }, good with { Factor = 1 }, good with { IncreaseAfter = 0 },
			good with { Cooldown = TimeSpan.FromSeconds(-1) }
		})
		{
			var act = () => new ScriptedChannel(Adaptive(bad, time));
			act.Should().Throw<ArgumentOutOfRangeException>();
		}
	}
}
