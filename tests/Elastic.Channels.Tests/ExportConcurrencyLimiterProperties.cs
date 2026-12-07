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
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// Properties of <see cref="ExportConcurrencyLimiter"/>, written from <c>docs/architecture/export-concurrency.md</c>: a model of the rules, run
/// against generated sequences of operations; the linearizability of the operations under real concurrency; and channels that share a limiter.
/// </summary>
// Alone, not next to the other classes: each granted acquisition continues on the thread pool, and a CI runner whose pool the other tests keep busy
// (a Windows run timed out on a grant that the same seed gives at once on a laptop) is a reason to fail that says nothing about the limiter.
[NotInParallel]
public class ExportConcurrencyLimiterProperties
{
	private enum Status { Queued, Granted, Cancelled, Failed }

	private sealed class MReg(ExportConcurrencyLimiter.Registration actual, int guaranteed)
	{
		public ExportConcurrencyLimiter.Registration Actual { get; } = actual;
		public int G { get; } = guaranteed;
		public int Held { get; set; }
		public bool Alive { get; set; } = true;
	}

	private sealed class MWaiter(MReg reg, Task<ExportConcurrencyLimiter.Lease> task, CancellationTokenSource cts)
	{
		public MReg Reg { get; } = reg;
		public Task<ExportConcurrencyLimiter.Lease> Task { get; } = task;
		public CancellationTokenSource Cts { get; } = cts;
		public Status Status { get; set; } = Status.Queued;
		public bool Collected { get; set; }
	}

	/// <summary>
	/// The rules of the specification, written out plainly: who may take a slot, who waits, who is let in when something is released.
	/// </summary>
	private sealed class Model(int total)
	{
		public int Total { get; } = total;
		public List<MReg> Regs { get; } = [];
		public List<MWaiter> Queue { get; } = [];
		public List<(MReg Reg, ExportConcurrencyLimiter.Lease Lease)> Leases { get; } = [];
		public int Held => Regs.Sum(r => r.Held);

		public bool May(MReg r)
		{
			var held = Held;
			if (held >= Total)
				return false;
			var reserved = Regs.Where(x => x.Alive).Sum(x => Math.Max(0, x.G - x.Held));
			return r.Held < r.G || Total - held > reserved;
		}

		public void Pump()
		{
			while (Queue.FirstOrDefault(w => w.Status == Status.Queued && May(w.Reg)) is { } w)
			{
				w.Status = Status.Granted;
				w.Reg.Held++;
			}
			_ = Queue.RemoveAll(w => w.Status != Status.Queued);
		}
	}

	private static readonly Gen<(int Kind, int A, int B)> Ops = Gen.Select(Gen.Int[0, 5], Gen.Int[0, 7], Gen.Int[0, 3]);

	/// <summary>
	/// Any sequence of registering, deregistering, acquiring, trying, releasing and cancelling leaves the limiter in the state the rules give, and
	/// after every step the invariants hold: never more held than the total, the held slots add up, nobody inside their guarantee waits while a slot is free,
	/// and nobody waits that could take a slot. At the end, once everything is released and deregistered, nothing is held or waiting.
	/// </summary>
	[Test]
	public async Task TheLimiterFollowsTheRulesOfTheSpecificationWhateverTheSequenceOfOperations()
	{
		await Gen.Select(Gen.Int[1, 6], Ops.Array[1, 60]).SampleAsync(async x =>
		{
			var (total, ops) = x;
			var limiter = new ExportConcurrencyLimiter(total);
			var model = new Model(total);
			List<MWaiter> allWaiters = [];

			void Deregister(MReg r)
			{
				r.Actual.Dispose();
				r.Alive = false;
				foreach (var w in model.Queue.Where(w => w.Reg == r))
					w.Status = Status.Failed;
				model.Pump();
			}

			void ReleaseLease((MReg Reg, ExportConcurrencyLimiter.Lease Lease) held)
			{
				_ = model.Leases.Remove(held);
				held.Lease.Dispose();
				held.Lease.Dispose(); // twice gives the slot back once
				held.Reg.Held--;
				model.Pump();
			}

			// the leases of the waiters that were granted are in hand: they are what a release works on
			async Task CollectAsync()
			{
				foreach (var w in allWaiters.Where(w => w.Status == Status.Granted && !w.Collected).ToList())
				{
					w.Collected = true;
					model.Leases.Add((w.Reg, await w.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false)));
				}
			}

			foreach (var (kind, a, b) in ops)
			{
				var alive = model.Regs.Where(r => r.Alive).ToList();
				switch (kind)
				{
					case 0: // register with a guarantee of b
					{
						var committed = alive.Sum(r => r.G);
						if (committed + b > total)
						{
							var act = () => limiter.Register(b);
							act.Should().Throw<InvalidOperationException>("the guarantees would be more than the total");
						}
						else
						{
							model.Regs.Add(new MReg(limiter.Register(b), b));
							model.Pump();
						}
						break;
					}
					case 1 when alive.Count > 0: // deregister
					{
						Deregister(alive[a % alive.Count]);
						break;
					}
					case 2 when alive.Count > 0: // acquire
					{
						var r = alive[a % alive.Count];
						var cts = new CancellationTokenSource();
						var task = r.Actual.AcquireAsync(cts.Token).AsTask();
						var w = new MWaiter(r, task, cts);
						if (model.May(r))
						{
							w.Status = Status.Granted;
							r.Held++;
						}
						else
						{
							model.Queue.Add(w);
						}
						allWaiters.Add(w);
						break;
					}
					case 3 when alive.Count > 0: // try to acquire
					{
						var r = alive[a % alive.Count];
						var lease = r.Actual.TryAcquire();
						if (model.May(r))
						{
							lease.Should().NotBeNull("the rules let this registration take a slot");
							r.Held++;
							model.Leases.Add((r, lease!));
						}
						else
						{
							lease.Should().BeNull("the rules make this registration wait");
						}
						break;
					}
					case 4 when model.Leases.Count > 0: // release a lease
					{
						ReleaseLease(model.Leases[a % model.Leases.Count]);
						break;
					}
					case 5 when model.Queue.Count > 0: // cancel a queued wait
					{
						var w = model.Queue[a % model.Queue.Count];
						w.Status = Status.Cancelled;
						w.Cts.Cancel();
						model.Pump();
						break;
					}
				}

				await CollectAsync().ConfigureAwait(false);

				limiter.Held.Should().Be(model.Held);
				limiter.Held.Should().BeLessThanOrEqualTo(total, "never more slots held than there are");
				limiter.Waiting.Should().Be(model.Queue.Count);
				foreach (var r in model.Regs)
					r.Actual.HeldSlots.Should().Be(r.Held);
				model.Regs.Sum(r => r.Actual.HeldSlots).Should().Be(limiter.Held, "the slots held by the registrations add up");
				foreach (var r in model.Regs.Where(r => r.Alive && r.Held < r.G && model.Queue.Any(w => w.Reg == r)))
					limiter.Held.Should().Be(total, "inside its guarantee a registration waits only while every slot is held");
				model.Queue.Should().OnlyContain(w => !model.May(w.Reg), "nobody waits who could take a slot");
			}

			// the end: everything that was held is given back, everything registered is deregistered
			// (a deregistration lets the waiters of the others in, so the leases are collected and given back as they come)
			foreach (var r in model.Regs.Where(r => r.Alive).ToList())
			{
				Deregister(r);
				await CollectAsync().ConfigureAwait(false);
			}
			while (model.Leases.Count > 0)
				ReleaseLease(model.Leases[0]);
			limiter.Held.Should().Be(0);
			limiter.Waiting.Should().Be(0);
			foreach (var w in allWaiters.Where(w => w.Status is Status.Cancelled or Status.Failed))
			{
				var act = async () => await w.Task.ConfigureAwait(false);
				if (w.Status == Status.Cancelled)
					await act.Should().ThrowAsync<OperationCanceledException>();
				else
					await act.Should().ThrowAsync<ObjectDisposedException>();
			}
		}, iter: 300);
	}

	private sealed class Rig(int total, int[] guarantees)
	{
		public ExportConcurrencyLimiter Limiter { get; } = new(total);
		public ExportConcurrencyLimiter.Registration[] Regs { get; set; } = [];
		public ConcurrentStack<ExportConcurrencyLimiter.Lease>[] Leases { get; } = guarantees.Select(_ => new ConcurrentStack<ExportConcurrencyLimiter.Lease>()).ToArray();
		public int[] Guarantees { get; } = guarantees;
		public int Total { get; } = total;

		public Rig Start()
		{
			Regs = Guarantees.Select(Limiter.Register).ToArray();
			return this;
		}
	}

	private sealed class SequentialModel(int total, int[] guarantees)
	{
		public int[] Held { get; } = new int[guarantees.Length];

		public void TryAcquire(int i)
		{
			var held = Held.Sum();
			if (held >= total)
				return;
			var reserved = guarantees.Select((g, j) => Math.Max(0, g - Held[j])).Sum();
			if (Held[i] < guarantees[i] || total - held > reserved)
				Held[i]++;
		}

		public void Release(int i)
		{
			if (Held[i] > 0)
				Held[i]--;
		}
	}

	private static readonly Gen<(Rig, SequentialModel)> Initial =
		Gen.Select(Gen.Int[1, 5], Gen.Int[0, 2].Array[1, 3]).Select(x =>
		{
			var (total, wanted) = x;
			// guarantees that fit: each one is cut to what is left
			var left = total;
			var guarantees = wanted.Select(g => { var cut = Math.Min(g, left); left -= cut; return cut; }).ToArray();
			return (new Rig(total, guarantees).Start(), new SequentialModel(total, guarantees));
		});

	/// <summary>
	/// Taking and giving back slots from several threads at once gives a state that some one-at-a-time order of the same operations gives (the
	/// linearizability of invariant 6), checked against a sequential model of the rules.
	/// </summary>
	[Test]
	public void ConcurrentAcquiresAndReleasesAreLinearizable()
	{
		Check.SampleParallel(
			Initial,
			Gen.Int[0, 2].Operation<Rig, SequentialModel>(
				(rig, i) =>
				{
					// taking a slot and keeping the lease is one operation of the registration: without the lock a release that runs between the
					// two finds no lease to give back while the limiter already counts the slot, and no order of whole operations explains that
					var leases = rig.Leases[i % rig.Regs.Length];
					lock (leases)
						if (rig.Regs[i % rig.Regs.Length].TryAcquire() is { } lease)
							leases.Push(lease);
				},
				(model, i) => model.TryAcquire(i % model.Held.Length)),
			Gen.Int[0, 2].Operation<Rig, SequentialModel>(
				(rig, i) =>
				{
					var leases = rig.Leases[i % rig.Regs.Length];
					lock (leases)
						if (leases.TryPop(out var lease))
							lease.Dispose();
				},
				(model, i) => model.Release(i % model.Held.Length)),
			(rig, model) => rig.Limiter.Held == model.Held.Sum() && rig.Regs.Select((r, i) => r.HeldSlots == model.Held[i]).All(b => b),
			iter: 200);
	}

	/// <summary>
	/// Channels that share a limiter never run more exports than the limiter has slots, together, nor more than their own concurrency each.
	/// Every item they accepted ends exactly once, whether its export succeeded or threw, and when they are done the limiter holds nothing.
	/// </summary>
	[Test]
	public async Task ChannelsThatShareALimiterNeverExceedItAndLoseNothing()
	{
		var plan = Gen.Select(
			Gen.Int[1, 4],
			Gen.Select(Gen.Int[1, 3], Gen.Int[0, 25], Gen.Int[0, 4], Gen.Int[0, 7]).Array[1, 3]);
		await plan.SampleAsync(async x =>
		{
			var (total, channelPlans) = x;
			var limiter = new ExportConcurrencyLimiter(total);
			var running = 0;
			var highest = 0;
			var perChannelHighest = new int[channelPlans.Length];
			var channels = new List<ScriptedChannel>();
			var written = new List<int>[channelPlans.Length];

			for (var c = 0; c < channelPlans.Length; c++)
			{
				var index = c;
				var (concurrency, items, yields, throwEvery) = channelPlans[c];
				var local = 0;
				var options = ScriptedChannel.Opts(inbound: 100, outbound: 3, concurrency: concurrency, maxRetries: 0, configure: o =>
				{
					o.BufferOptions.SharedExportLimiter = limiter;
					// the guarantees together fit and leave one slot nobody reserved, so that a channel without a guarantee can make progress
					o.BufferOptions.ExportGuaranteedSlots = index < total - 1 ? 1 : 0;
				});
				var calls = 0;
				var channel = new ScriptedChannel(options, async (_, _, _) =>
				{
					var now = Interlocked.Increment(ref running);
					var mine = Interlocked.Increment(ref local);
					InterlockedMax(ref highest, now);
					InterlockedMax(ref perChannelHighest[index], mine);
					try
					{
						for (var y = 0; y < yields; y++)
							await Task.Yield();
						if (throwEvery > 0 && Interlocked.Increment(ref calls) % throwEvery == 0)
							throw new InvalidOperationException("scripted");
						return new Response();
					}
					finally
					{
						_ = Interlocked.Decrement(ref local);
						_ = Interlocked.Decrement(ref running);
					}
				});
				channels.Add(channel);
				written[c] = [];
			}

			try
			{
				await Task.WhenAll(channels.Select((channel, c) => Task.Run(async () =>
				{
					for (var i = 0; i < channelPlans[c].Item2; i++)
					{
						(await channel.WaitToWriteAsync(new Item(i)).ConfigureAwait(false)).Should().BeTrue();
						written[c].Add(i);
					}
					(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false)).Should().BeTrue("the channel drains");
				}))).ConfigureAwait(false);

				highest.Should().BeLessThanOrEqualTo(total, "the exports of all channels together never exceed the slots of the limiter");
				for (var c = 0; c < channels.Count; c++)
				{
					perChannelHighest[c].Should().BeLessThanOrEqualTo(channelPlans[c].Item1, "a channel still keeps to its own concurrency");
					var seen = channels[c].Calls.SelectMany(call => call.Ids).OrderBy(i => i).ToArray();
					seen.Should().Equal(written[c].OrderBy(i => i), "every item is exported once: no retries are configured, so a throw ends its items as exhausted");
				}
				limiter.Held.Should().Be(0, "every export gave its slot back");
				limiter.Waiting.Should().Be(0);
			}
			finally
			{
				foreach (var channel in channels)
					channel.Dispose();
			}
			limiter.Held.Should().Be(0);
		}, iter: 40);
	}

	private static void InterlockedMax(ref int target, int value)
	{
		int current;
		while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
	}
}
