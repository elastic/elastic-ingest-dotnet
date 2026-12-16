// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using TUnit.Core;

namespace Elastic.Channels.Tests;

/// <summary>
/// Properties of <see cref="GuaranteedBudget"/>: the rules of <c>ExportConcurrencyLimiterProperties</c> for acquisitions of any number of units, the
/// order in which waiting registrations are served (arrival, or weight), and the request to give units back. Written as a plain model of the rules and
/// run against generated sequences of operations.
/// </summary>
[NotInParallel]
public class GuaranteedBudgetProperties
{
	private enum Status { Queued, Granted, Cancelled, Failed }

	private sealed class MReg(int id, GuaranteedBudget.Registration actual, long guaranteed, int weight)
	{
		public int Id { get; } = id;
		public GuaranteedBudget.Registration Actual { get; } = actual;
		public long G { get; } = guaranteed;
		public int W { get; } = weight;
		public long Held { get; set; }
		public long Asked { get; set; }
		public bool Alive { get; set; } = true;
	}

	private sealed class MWaiter(MReg reg, long units, Task<GuaranteedBudget.Lease> task, CancellationTokenSource cts)
	{
		public MReg Reg { get; } = reg;
		public long Units { get; } = units;
		public Task<GuaranteedBudget.Lease> Task { get; } = task;
		public CancellationTokenSource Cts { get; } = cts;
		public Status Status { get; set; } = Status.Queued;
		public bool Collected { get; set; }
		public bool Asked { get; set; }
	}

	/// <summary>The rules, written out plainly.</summary>
	private sealed class Model(long total, BudgetOrder order)
	{
		public List<MReg> Regs { get; } = [];
		public List<MWaiter> Queue { get; } = [];
		public List<(MReg Reg, GuaranteedBudget.Lease Lease)> Leases { get; } = [];
		public long Held => Regs.Sum(r => r.Held);

		public static long Inside(MReg r, long units) => Math.Max(0, Math.Min(units, r.G - r.Held));

		public bool May(MReg r, long units)
		{
			if (Held + units > total)
				return false;
			var inside = Inside(r, units);
			if (inside == units)
				return true;
			var reserved = Regs.Where(x => x.Alive).Sum(x => Math.Max(0, x.G - x.Held));
			return total - Held - units >= reserved - inside;
		}

		private MWaiter? Next()
		{
			var eligible = Queue.Where(w => w.Status == Status.Queued && May(w.Reg, w.Units)).ToList();
			if (eligible.Count == 0)
				return null;
			if (order == BudgetOrder.Fifo)
				return eligible[0];
			// weighted: a waiter whose units are all guaranteed goes first, then whoever holds the least for its weight; arrival breaks a tie
			var inside = eligible.FirstOrDefault(w => Inside(w.Reg, w.Units) == w.Units);
			if (inside is not null)
				return inside;
			var best = eligible[0];
			foreach (var w in eligible.Skip(1))
				if (w.Reg.Held * best.Reg.W < best.Reg.Held * w.Reg.W)
					best = w;
			return best;
		}

		public void Pump()
		{
			while (Next() is { } w)
			{
				w.Status = Status.Granted;
				w.Reg.Held += w.Units;
			}
			_ = Queue.RemoveAll(w => w.Status != Status.Queued);
		}

		/// <summary>Who is asked to give back what, for the waiters that are inside their guarantee and were not asked yet.</summary>
		public List<(int Reg, long Units)> Reclaims()
		{
			List<(int, long)> asks = [];
			foreach (var w in Queue.Where(w => !w.Asked && Inside(w.Reg, w.Units) == w.Units))
			{
				w.Asked = true;
				var wanted = w.Units;
				foreach (var b in Regs.Where(r => r.Alive))
				{
					if (wanted <= 0)
						break;
					var excess = b.Held - b.G - b.Asked;
					if (b == w.Reg || excess <= 0)
						continue;
					var ask = Math.Min(excess, wanted);
					wanted -= ask;
					b.Asked += ask;
					asks.Add((b.Id, ask));
				}
			}
			return asks;
		}
	}

	private static readonly Gen<(int Kind, int A, int B, int C)> Ops = Gen.Select(Gen.Int[0, 5], Gen.Int[0, 7], Gen.Int[0, 3], Gen.Int[1, 3]);

	/// <summary>
	/// Any sequence of registering, deregistering, acquiring, trying, releasing and cancelling, for any number of units and in either order, leaves the
	/// budget in the state the rules give; after every step never more is held than the total, what the registrations hold adds up, a registration
	/// whose units are all guaranteed waits only while they are not free, and nobody waits who could take their units. A request to give units
	/// back goes to a registration that holds more than its guarantee, for no more than that, and only for a waiter that is inside its guarantee.
	/// </summary>
	[Test]
	public async Task TheBudgetFollowsTheRulesWhateverTheSequenceOfOperations()
	{
		await Gen.Select(Gen.Int[1, 8], Gen.Bool, Ops.Array[1, 60]).SampleAsync(async x =>
		{
			var (total, weighted, ops) = x;
			var order = weighted ? BudgetOrder.Weighted : BudgetOrder.Fifo;
			var budget = new GuaranteedBudget(total, order);
			var model = new Model(total, order);
			List<MWaiter> allWaiters = [];
			List<(int Reg, long Units)> asks = [];
			var nextId = 0;

			void Deregister(MReg r)
			{
				r.Actual.Dispose();
				r.Alive = false;
				foreach (var w in model.Queue.Where(w => w.Reg == r))
					w.Status = Status.Failed;
				model.Pump();
			}

			void ReleaseLease((MReg Reg, GuaranteedBudget.Lease Lease) held)
			{
				_ = model.Leases.Remove(held);
				held.Lease.Dispose();
				held.Lease.Dispose(); // twice gives the units back once
				held.Reg.Held -= held.Lease.Units;
				held.Reg.Asked = Math.Max(0, held.Reg.Asked - held.Lease.Units);
			}

			async Task CollectAsync()
			{
				foreach (var w in allWaiters.Where(w => w.Status == Status.Granted && !w.Collected).ToList())
				{
					w.Collected = true;
					model.Leases.Add((w.Reg, await w.Task.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false)));
				}
			}

			foreach (var (kind, a, b, c) in ops)
			{
				var alive = model.Regs.Where(r => r.Alive).ToList();
				var units = Math.Min(c, total);
				// what the budget asked of its holders during this step, to be compared with what the rules say it should ask
				var expectedAsks = new List<(int Reg, long Units)>();
				var excessBefore = alive.ToDictionary(r => r.Id, r => Math.Max(0, r.Held - r.G - r.Asked));
				asks.Clear();

				switch (kind)
				{
					case 0: // register with a guarantee of b and a weight of a % 3 + 1
					{
						var committed = alive.Sum(r => r.G);
						if (committed + b > total)
						{
							var act = () => budget.Register(b);
							act.Should().Throw<InvalidOperationException>("the guarantees would be more than the total");
						}
						else
						{
							var id = nextId++;
							var actual = budget.Register(b, a % 3 + 1, u => asks.Add((id, u)));
							model.Regs.Add(new MReg(id, actual, b, a % 3 + 1));
							model.Pump();
						}
						break;
					}
					case 1 when alive.Count > 0:
					{
						Deregister(alive[a % alive.Count]);
						break;
					}
					case 2 when alive.Count > 0: // acquire
					{
						var r = alive[a % alive.Count];
						var cts = new CancellationTokenSource();
						var task = r.Actual.AcquireAsync(units, cts.Token).AsTask();
						var w = new MWaiter(r, units, task, cts);
						if (model.May(r, units))
						{
							w.Status = Status.Granted;
							r.Held += units;
						}
						else
						{
							model.Queue.Add(w);
							expectedAsks.AddRange(model.Reclaims());
						}
						allWaiters.Add(w);
						break;
					}
					case 3 when alive.Count > 0: // try to acquire
					{
						var r = alive[a % alive.Count];
						var lease = r.Actual.TryAcquire(units);
						if (model.May(r, units))
						{
							lease.Should().NotBeNull("the rules let this registration take the units");
							r.Held += units;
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
						model.Pump();
						expectedAsks.AddRange(model.Reclaims());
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

				budget.Held.Should().Be(model.Held);
				budget.Held.Should().BeLessThanOrEqualTo(total, "never more units held than there are");
				budget.Waiting.Should().Be(model.Queue.Count);
				foreach (var r in model.Regs)
					r.Actual.HeldUnits.Should().Be(r.Held);
				model.Regs.Sum(r => r.Actual.HeldUnits).Should().Be(budget.Held, "the units held by the registrations add up");
				foreach (var w in model.Queue.Where(w => Model.Inside(w.Reg, w.Units) == w.Units))
					(budget.Held + w.Units).Should().BeGreaterThan(total, "units that are all guaranteed are waited for only while they are not free");
				model.Queue.Should().OnlyContain(w => !model.May(w.Reg, w.Units), "nobody waits who could take their units");

				asks.Should().Equal(expectedAsks, "units are asked back for the waiters inside their guarantee, from the registrations that borrowed");
				foreach (var (reg, askedUnits) in asks.GroupBy(a => a.Reg).Select(g => (g.Key, g.Sum(a => a.Units))))
					askedUnits.Should().BeLessThanOrEqualTo(excessBefore.GetValueOrDefault(reg), "no registration is asked for more than it borrowed");
			}

			// the end: everything registered is deregistered and everything held is given back
			foreach (var r in model.Regs.Where(r => r.Alive).ToList())
			{
				Deregister(r);
				await CollectAsync().ConfigureAwait(false);
			}
			while (model.Leases.Count > 0)
			{
				ReleaseLease(model.Leases[0]);
				model.Pump();
				await CollectAsync().ConfigureAwait(false);
			}
			budget.Held.Should().Be(0);
			budget.Waiting.Should().Be(0);
		}, iter: 400);
	}

	/// <summary>
	/// The borrowed capacity goes to the registration that holds the least for its weight. With weights of 3 and 1, both queued for more than there
	/// is, and the budget freed one unit at a time, the heavier registration ends with three units to the lighter one's one.
	/// </summary>
	[Test]
	public void WeightsShareTheBorrowedCapacityInProportion()
	{
		var budget = new GuaranteedBudget(8, BudgetOrder.Weighted);
		using var filler = budget.Register(0);
		using var heavy = budget.Register(0, 3);
		using var light = budget.Register(0, 1);

		// the budget is full, and both sides queue for more than there is
		var held = Enumerable.Range(0, 8).Select(_ => filler.TryAcquire()!).ToList();
		var heavyWaits = Enumerable.Range(0, 8).Select(_ => heavy.AcquireAsync().AsTask()).ToList();
		var lightWaits = Enumerable.Range(0, 8).Select(_ => light.AcquireAsync().AsTask()).ToList();
		budget.Waiting.Should().Be(16);

		// free the units one by one: each goes to the registration that holds the least for its weight
		foreach (var l in held)
			l.Dispose();

		budget.Held.Should().Be(8, "the freed units went to the waiters");
		heavy.HeldUnits.Should().Be(6, "the heavier registration has the share its weight gives");
		light.HeldUnits.Should().Be(2);
		heavyWaits.Should().NotBeEmpty();
		lightWaits.Should().NotBeEmpty();
	}

	/// <summary>
	/// A registration inside its guarantee is made to wait only while another borrows: the borrower is asked to give units back and the units it gives go
	/// to the waiter, not to a registration that came before it in the queue.
	/// </summary>
	[Test]
	public async Task AnAskedBorrowerGivesUnitsToTheWaiterInsideItsGuarantee()
	{
		var budget = new GuaranteedBudget(4);
		List<GuaranteedBudget.Lease> borrowed = [];
		using var low = budget.Register(0, 1, units =>
		{
			// the handler gives back the units that are asked for, and no more than it borrowed
			for (var i = 0L; i < units && borrowed.Count > 0; i++)
			{
				borrowed[^1].Dispose();
				borrowed.RemoveAt(borrowed.Count - 1);
			}
		});
		for (var i = 0; i < 4; i++)
			borrowed.Add(low.TryAcquire()!);
		budget.Held.Should().Be(4);

		using var high = budget.Register(2);
		var wait = high.AcquireAsync(2).AsTask();

		var lease = await wait.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		lease.Units.Should().Be(2);
		low.HeldUnits.Should().Be(2, "the borrower gave back exactly what the guaranteed registration needed");
		high.HeldUnits.Should().Be(2);
	}

	/// <summary>Two waiters inside their guarantee and a borrower that has one unit over: the second waiter is sent on to the next borrower, and the first one's unit is not asked for twice.</summary>
	[Test]
	public void TwoWaitersDoNotAskTheSameBorrowedUnitTwice()
	{
		var budget = new GuaranteedBudget(4);
		List<(string Who, long Units)> asks = [];
		using var b = budget.Register(1, 1, u => asks.Add(("b", u)));
		using var c = budget.Register(0, 1, u => asks.Add(("c", u)));
		// both borrowed everything before the others registered
		var held = new[] { b.TryAcquire(2)!, c.TryAcquire(2)! };
		held.Should().NotContainNulls();
		using var a1 = budget.Register(1);
		using var a2 = budget.Register(1);

		var w1 = a1.AcquireAsync().AsTask();
		var w2 = a2.AcquireAsync().AsTask();

		asks.Should().Equal([("b", 1L), ("c", 1L)], "b has one unit over its guarantee, and the next waiter is sent to c");
		w1.IsCompleted.Should().BeFalse();
		w2.IsCompleted.Should().BeFalse();
	}
}
