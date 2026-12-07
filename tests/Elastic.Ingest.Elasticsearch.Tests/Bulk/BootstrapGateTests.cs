// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>The gate with real concurrency: exports that arrive together run the bootstrap once, and none passes before it is done.</summary>
public class BootstrapGateTests
{
	[Test]
	public async Task ExportsThatArriveTogetherRunTheBootstrapOnceAndNoneWentAheadBeforeItWasDone()
	{
		var gate = new BootstrapGate();
		var runs = 0;
		var done = 0;
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var passedBeforeDone = 0;

		async Task Export()
		{
			await gate.EnsureAsync(async _ =>
			{
				Interlocked.Increment(ref runs);
				await release.Task;
				Volatile.Write(ref done, 1);
			}, CancellationToken.None);
			if (Volatile.Read(ref done) == 0)
				Interlocked.Increment(ref passedBeforeDone);
		}

		var exports = Enumerable.Range(0, 32).Select(_ => Task.Run(Export)).ToArray();
		await Task.Delay(50); // every export has reached the gate and is waiting at it, or runs the bootstrap
		exports.Should().OnlyContain(e => !e.IsCompleted, "nothing passes while the bootstrap runs");
		release.SetResult(true);
		await Task.WhenAll(exports);

		runs.Should().Be(1);
		passedBeforeDone.Should().Be(0);
		gate.State.Should().Be(BootstrapGateState.Ready);
	}

	[Test]
	public async Task AFailedBootstrapFailsTheExportsThatWaitedForItAndTheNextOneRunsItAgain()
	{
		var gate = new BootstrapGate();
		var runs = 0;
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		var started = 0;
		Task Export(bool succeed) => Task.Run(() =>
		{
			Interlocked.Increment(ref started);
			return gate.EnsureAsync(async _ =>
			{
				Interlocked.Increment(ref runs);
				await release.Task;
				if (!succeed)
					throw new InvalidOperationException("the bootstrap failed");
			}, CancellationToken.None);
		});

		var exports = Enumerable.Range(0, 8).Select(_ => Export(succeed: false)).ToArray();
		// an export that reaches the gate after the failure runs the bootstrap itself, which is right: wait until every export has started
		// before the bootstrap is released, a thread pool that is slow to start them must not decide the outcome
		while (Volatile.Read(ref started) < exports.Length)
			await Task.Yield();
		await Task.Delay(50);
		release.SetResult(true);
		var outcomes = await Task.WhenAll(exports.Select(async e => { try { await e; return null; } catch (Exception ex) { return ex; } }));

		outcomes.Should().OnlyContain(e => e is InvalidOperationException, "the one that ran it and the ones that waited for it all fail");
		runs.Should().Be(1, "the waiting exports did not run a bootstrap of their own");
		gate.State.Should().Be(BootstrapGateState.NotBootstrapped);

		await gate.EnsureAsync(_ => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, CancellationToken.None);

		runs.Should().Be(2, "the next export after a failure runs it again");
		gate.State.Should().Be(BootstrapGateState.Ready);
	}

	[Test]
	public async Task ACancelledBootstrapFailsTheExportAndLeavesTheGateOpenForARetry()
	{
		var gate = new BootstrapGate();
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		var cancelled = async () => await gate.EnsureAsync(token => Task.Delay(Timeout.Infinite, token), cts.Token);

		await cancelled.Should().ThrowAsync<OperationCanceledException>();
		gate.State.Should().Be(BootstrapGateState.NotBootstrapped);
	}
}
