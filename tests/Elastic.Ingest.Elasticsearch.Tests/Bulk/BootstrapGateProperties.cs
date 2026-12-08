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

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>The gate under generated concurrency: any number of exports, with a bootstrap that fails a generated number of times.</summary>
public class BootstrapGateProperties
{
	[Test]
	public async Task NoExportPassesBeforeASuccessfulBootstrapFinishedAndItRunsOnceOnceItSucceeded() =>
		await Gen.Select(Gen.Int[1, 12], Gen.Int[0, 3], Gen.Int[0, 3]).SampleAsync(async x =>
		{
			var (exports, failures, rounds) = x;
			var gate = new BootstrapGate();
			var attempts = 0;
			var succeeded = 0;

			Task Bootstrap(CancellationToken _) => Run();
			async Task Run()
			{
				var attempt = Interlocked.Increment(ref attempts);
				await Task.Yield();
				await Task.Yield();
				if (attempt <= failures)
					throw new InvalidOperationException("bootstrap failed");
				Interlocked.Increment(ref succeeded);
			}

			// every export either throws the bootstrap's failure or returns after a bootstrap that succeeded
			async Task<bool> Export()
			{
				try
				{
					await gate.EnsureAsync(Bootstrap, CancellationToken.None);
					return Volatile.Read(ref succeeded) > 0;
				}
				catch (InvalidOperationException)
				{
					return true;
				}
			}

			for (var round = 0; round <= rounds; round++)
			{
				var results = await Task.WhenAll(Enumerable.Range(0, exports).Select(_ => Task.Run(Export)));
				results.Should().OnlyContain(r => r, "an export passed the gate before a bootstrap had succeeded");
			}

			// exports that came too few times leave failures to retry: each further export retries one
			while (gate.State != BootstrapGateState.Ready)
			{
				try { await gate.EnsureAsync(Bootstrap, CancellationToken.None); }
				catch (InvalidOperationException) { }
			}

			// the gate is open for good once a bootstrap succeeded: a further export never runs it again
			await gate.EnsureAsync(Bootstrap, CancellationToken.None);
			succeeded.Should().Be(1, "the bootstrap ran again after it had succeeded");
			attempts.Should().Be(failures + 1, "every failure is retried once by the next export, and nothing else runs the bootstrap");
			gate.State.Should().Be(BootstrapGateState.Ready);
		}, iter: 200);

	private sealed class Rig
	{
		public readonly BootstrapGate Gate = new();
		public int Attempts;
		public async Task Bootstrap(CancellationToken _)
		{
			Interlocked.Increment(ref Attempts);
			await Task.Yield();
		}
	}

	private sealed class SequentialModel
	{
		public bool Ready;
		public int Attempts;

		public void Export()
		{
			if (Ready)
				return;
			Ready = true;
			Attempts++;
		}

		// a bootstrap the caller ran: the gate is open and the exports that come after it run nothing
		public void Explicit() => Ready = true;
	}

	/// <summary>
	/// Exports racing at the gate, and a bootstrap that the caller ran racing them, leave a state that some one-at-a-time order of the same
	/// calls leaves: ready, the bootstrap run once at most, and not at all when the caller's came first (the linearizability of the gate),
	/// checked against a sequential model.
	/// </summary>
	[Test]
	public void ConcurrentExportsAreLinearizable() =>
		Check.SampleParallel(
			Gen.Const(0).Select(_ => (new Rig(), new SequentialModel())),
			Gen.Const(0).Operation<Rig, SequentialModel>(
				(rig, _) => rig.Gate.EnsureAsync(rig.Bootstrap, CancellationToken.None).GetAwaiter().GetResult(),
				(model, _) => model.Export()),
			Gen.Const(0).Operation<Rig, SequentialModel>(
				new Action<Rig, int>((rig, _) => rig.Gate.ExplicitlyBootstrapped()),
				new Action<SequentialModel, int>((model, _) => model.Explicit())),
			Gen.Const(0).Operation<Rig, SequentialModel>(
				new Action<Rig, int>((rig, _) => rig.Gate.State.ToString()),
				new Action<SequentialModel, int>((_, _) => { })),
			(rig, model) => (rig.Gate.State == BootstrapGateState.Ready) == model.Ready && rig.Attempts == model.Attempts,
			iter: 200);
}
