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
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>Invariants 7 to 9 of the metrics section of <c>docs/architecture/channel-lifecycle.md</c>: what is said about adaptive concurrency and the shared limiter.</summary>
public class AdaptiveMetricsProperties
{
	private static long Counter;

	private static string Name() => $"adaptive-metrics-{Interlocked.Increment(ref Counter)}";

	private static readonly Gen<(int Min, int Ceiling, double Factor, int IncreaseAfter, int CooldownMillis)> SettingsGen =
		Gen.Select(Gen.Int[1, 3], Gen.Int[0, 5], Gen.OneOf(0.25, 0.5, 0.75), Gen.Int[1, 4], Gen.Int[0, 1500])
			.Select(x => (x.Item1, x.Item1 + x.Item2, x.Item3, x.Item4, x.Item5));

	/// <summary>
	/// A channel fed one export at a time ends with the counts of changes the rule gives for the same observations, one per observation that moved the
	/// target and in its direction, and the target gauge reads what the channel says its target is, after every step.
	/// </summary>
	[Test]
	public async Task EveryChangeOfTheTargetIsCountedOnceInItsDirectionAndTheGaugeIsTheTarget()
	{
		await Gen.Select(SettingsGen, Gen.Select(Gen.Bool, Gen.Int[0, 1500]).Array[1, 25]).SampleAsync(async x =>
		{
			var (c, steps) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var time = new FakeTimeProvider();
			var call = 0;
			var options = ScriptedChannel.Opts(inbound: 100, outbound: 1, concurrency: c.Ceiling, maxRetries: 0, lifetime: TimeSpan.FromHours(1), time: time, configure: o =>
			{
				o.EnableMetrics = true;
				o.MetricsName = name;
				o.BufferOptions.AdaptiveConcurrency = new AdaptiveConcurrency
				{
					Min = c.Min, DecreaseFactor = c.Factor, IncreaseAfter = c.IncreaseAfter, DecreaseCooldown = TimeSpan.FromMilliseconds(c.CooldownMillis)
				};
			});
			using var channel = new ScriptedChannel(options, (_, _, _) =>
			{
				var (pushedBack, _) = steps[Interlocked.Increment(ref call) - 1];
				return pushedBack ? Task.FromException<Response>(new InvalidOperationException("scripted")) : Task.FromResult(new Response());
			});

			var model = new AdaptiveState(c.Ceiling, 0, null);
			var now = TimeSpan.Zero;
			var down = 0;
			var up = 0;
			for (var i = 0; i < steps.Length; i++)
			{
				time.Advance(TimeSpan.FromMilliseconds(steps[i].Item2));
				now += TimeSpan.FromMilliseconds(steps[i].Item2);
				var next = AdaptiveRule.Next(model, steps[i].Item1, now, c.Min, c.Ceiling, c.Factor, c.IncreaseAfter, TimeSpan.FromMilliseconds(c.CooldownMillis));
				down += next.Target < model.Target ? 1 : 0;
				up += next.Target > model.Target ? 1 : 0;
				model = next;

				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
				var deadline = DateTime.UtcNow.AddSeconds(20);
				while ((Volatile.Read(ref call) <= i || channel.InflightExportOperations > 0) && DateTime.UtcNow < deadline)
					await Task.Delay(1).ConfigureAwait(false);

				metrics.Observe("elastic.channels.exports.target").Should().Be(channel.ExportConcurrencyTarget, "the gauge is the target of the channel");
			}

			metrics.Observe("elastic.channels.exports.target").Should().Be(model.Target);
			metrics.Sum("elastic.channels.exports.target.changes", ("direction", "decrease")).Should().Be(down);
			metrics.Sum("elastic.channels.exports.target.changes", ("direction", "increase")).Should().Be(up);
			metrics.Sum("elastic.channels.exports.target.changes").Should().Be(down + up, "nothing else is counted");
		}, iter: 40);
	}

	/// <summary>Without adaptive concurrency the target gauge is the concurrency and nothing is ever counted as a change.</summary>
	[Test]
	public async Task WithoutAdaptiveConcurrencyTheTargetIsTheConcurrencyAndNothingChanges()
	{
		await Gen.Int[1, 6].SampleAsync(async concurrency =>
		{
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var options = ScriptedChannel.Opts(inbound: 100, outbound: 1, concurrency: concurrency, maxRetries: 0, configure: o =>
			{
				o.EnableMetrics = true;
				o.MetricsName = name;
				o.BufferOptions.AdaptiveConcurrency = null;
			});
			using var channel = new ScriptedChannel(options, (_, _, _) => Task.FromException<Response>(new InvalidOperationException("scripted")));
			for (var i = 0; i < 5; i++)
				(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();

			metrics.Observe("elastic.channels.exports.target").Should().Be(concurrency);
			metrics.Count("elastic.channels.exports.target.changes").Should().Be(0);
		}, iter: 20);
	}

	/// <summary>
	/// While one export holds a slot of the shared limiter the channel reports one held slot, and after the drain none. A channel that does not share a
	/// limiter has no such instrument.
	/// </summary>
	[Test]
	public async Task HeldSlotsAreReportedOnlyForAChannelThatSharesALimiter()
	{
		await Gen.Select(Gen.Int[1, 4], Gen.Bool).SampleAsync(async x =>
		{
			var (total, shared) = x;
			var name = Name();
			using var metrics = new MetricsRecorder(name);
			var limiter = new ExportConcurrencyLimiter(total);
			var inside = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = ScriptedChannel.Opts(inbound: 100, outbound: 1, concurrency: 1, maxRetries: 0, configure: o =>
			{
				o.EnableMetrics = true;
				o.MetricsName = name;
				if (shared)
					o.BufferOptions.SharedExportLimiter = limiter;
			});
			using var channel = new ScriptedChannel(options, async (_, _, _) =>
			{
				_ = inside.TrySetResult(metrics.Observe("elastic.channels.exports.slots.held"));
				await release.Task.ConfigureAwait(false);
				return new Response();
			});
			(await channel.WaitToWriteAsync(new Item(0)).ConfigureAwait(false)).Should().BeTrue();

			var held = await inside.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
			if (shared)
				held.Should().Be(1, "one export holds one slot");
			else
				double.IsNaN(held).Should().BeTrue("a channel without a shared limiter has no such instrument");

			release.SetResult(true);
			(await Task.Run(() => channel.WaitForDrainAsync(TimeSpan.FromSeconds(20)).AsTask()).ConfigureAwait(false)).Should().BeTrue();
			if (shared)
				metrics.Observe("elastic.channels.exports.slots.held").Should().Be(0);
		}, iter: 30);
	}
}
