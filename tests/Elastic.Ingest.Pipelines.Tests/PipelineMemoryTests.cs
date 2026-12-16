// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Pipelines;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>The memory budget of the input channels: bytes of an estimate, charged when an event is admitted and given back when its batch is taken by the outputs.</summary>
public class PipelineMemoryTests
{
	private sealed class Gate : IDisposable
	{
		private readonly ManualResetEventSlim _open = new(false);

		/// <summary>A processor that holds its batch until the gate opens: what was admitted stays charged.</summary>
		public void Process(ReadOnlySpan<Item> input, List<Item> output)
		{
			_open.Wait();
			PipelineHostTests.KeepAll(input, output);
		}

		public void Open() => _open.Set();

		public void Dispose()
		{
			_open.Set();
			_open.Dispose();
		}
	}

	private static PipelineHostOptions Options(string dir, long memory)
	{
		var options = PipelineHostTests.HostOptions(dir);
		options.MemoryMaxBytes = memory;
		return options;
	}

	private static PipelineHostBuilder Add(PipelineHostBuilder builder, string name, string @class, Gate gate, int batch = 5, int processConcurrency = 1) =>
		builder.AddPipeline<Item, Item>(name, @class, gate.Process, p => p
			.AddOutput("out", PipelineHostTests.Direct(_ => { }))
			.MeasuredBy(_ => 100)
			.ConfigureInput(i => i.BufferOptions.OutboundBufferMaxSize = batch), processConcurrency);

	private static async Task<int> WriteUntilRefused(Pipeline<Item, Item> input, int limit = 50)
	{
		var accepted = 0;
		while (accepted < limit && input.TryWrite(new Item(accepted)))
			accepted++;
		return accepted;
	}

	[Test]
	public async Task AnEventIsChargedWhenAdmittedAndGivenBackWhenItsBatchHasBeenTakenByTheOutputs()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 1000), time), "p", "normal", gate).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");

		for (var i = 0; i < 5; i++)
			input.TryWrite(new Item(i)).Should().BeTrue();
		input.MemoryHeldBytes.Should().Be(500, "charged at admission, while the batch waits in the processor");
		host.MemoryBudget!.Held.Should().Be(500);

		gate.Open();
		await PipelineHostTests.Settled(() => input.MemoryHeldBytes == 0, "given back when the batch was taken by the outputs").ConfigureAwait(false);
		host.MemoryBudget.Held.Should().Be(0);
	}

	[Test]
	public async Task TryWriteIsRefusedWhenTheClassHasNoRoomAndWorksAgainWhenBytesAreGivenBack()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 300), time), "p", "normal", gate, batch: 3).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");

		(await WriteUntilRefused(input).ConfigureAwait(false)).Should().Be(3, "300 bytes of 100 byte events");
		input.MemoryRefusals.Should().Be(1);
		input.MemoryHeldBytes.Should().Be(300);

		gate.Open();
		await PipelineHostTests.Settled(() => input.MemoryHeldBytes == 0, "given back").ConfigureAwait(false);
		input.TryWrite(new Item(99)).Should().BeTrue();
	}

	[Test]
	public async Task AWaitingWriteIsGrantedWhenBytesAreGivenBack()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 300), time), "p", "normal", gate, batch: 3).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");
		for (var i = 0; i < 3; i++)
			input.TryWrite(new Item(i)).Should().BeTrue();

		var waiting = input.WaitToWriteAsync(new Item(3));
		waiting.IsCompleted.Should().BeFalse("the budget is spent");

		gate.Open();
		(await waiting.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false)).Should().BeTrue();
	}

	[Test]
	public async Task AClassKeepsItsGuaranteeWhileAnotherBorrowsEverythingElse()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		var options = Options(dir.Path, 1000);
		options.Classes["critical"].MemoryGuaranteePerPipelineBytes = 400;
		var builder = new PipelineHostBuilder(options, time);
		_ = Add(builder, "c", "critical", gate);
		_ = Add(builder, "b", "bulk", gate);
		using var host = builder.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		var bulk = await WriteUntilRefused(host.Get<Item, Item>("b")).ConfigureAwait(false);
		bulk.Should().Be(6, "bulk borrows what critical does not guarantee: 1000 less 400, in 100 byte events");
		var critical = await WriteUntilRefused(host.Get<Item, Item>("c")).ConfigureAwait(false);
		critical.Should().Be(4, "critical gets its guaranteed 400 although bulk filled the rest");
		host.MemoryBudget!.Held.Should().Be(1000);
	}

	[Test]
	public async Task ABatchIsChargedAsAWholeAndAnotherWaitsForItsRoom()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 300), time), "p", "normal", gate, processConcurrency: 4).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		// the processor runs on the thread that writes, and this one waits at the gate: write from another
		var first = Task.Run(async () => await pipeline.WriteBatchAsync(new[] { new Item(0), new Item(1), new Item(2) }).ConfigureAwait(false));
		await PipelineHostTests.Settled(() => pipeline.MemoryHeldBytes == 300, "three events of 100 bytes are charged at once").ConfigureAwait(false);
		var second = pipeline.WriteBatchAsync(new[] { new Item(3) }).AsTask();
		second.IsCompleted.Should().BeFalse("the budget is spent while the first batch is in the processor");

		gate.Open();
		await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		await PipelineHostTests.Settled(() => pipeline.MemoryHeldBytes == 0, "given back").ConfigureAwait(false);
	}

	[Test]
	public async Task AProcessorThatThrowsGivesBackTheMemoryAndThePlaceItTook()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		var fail = true;
		using var host = new PipelineHostBuilder(Options(dir.Path, 300), time)
			.AddPipeline<Item, Item>("p", "normal", (input, output) =>
			{
				if (Volatile.Read(ref fail))
					throw new InvalidOperationException("the processor broke");
				PipelineHostTests.KeepAll(input, output);
			}, p => p.AddOutput("out", PipelineHostTests.Direct(_ => { })).MeasuredBy(_ => 100), processConcurrency: 1)
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var pipeline = host.Get<Item, Item>("p");

		var act = async () => await pipeline.WriteBatchAsync(new[] { new Item(0), new Item(1), new Item(2) }).ConfigureAwait(false);
		await act.Should().ThrowAsync<InvalidOperationException>().ConfigureAwait(false);
		pipeline.MemoryHeldBytes.Should().Be(0);

		Volatile.Write(ref fail, false);
		await pipeline.WriteBatchAsync(new[] { new Item(3), new Item(4), new Item(5) }).AsTask().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
		pipeline.ProcessedBatches.Should().Be(1, "the one that threw is not counted, and the place of the pipeline was given back for the next");
	}

	[Test]
	public async Task AnInstanceThatIsAlreadyInFlightIsRefusedAndChargedOnce()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 1000), time), "p", "normal", gate).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");
		var item = new Item(1);
		input.TryWrite(item).Should().BeTrue();

		var act = () => input.TryWrite(item);
		act.Should().Throw<InvalidOperationException>();
		input.MemoryHeldBytes.Should().Be(100);
	}

	[Test]
	public async Task WithoutAMemoryBudgetNothingIsCharged()
	{
		using var dir = new PipelineHostTests.TempDir();
		using var gate = new Gate();
		var time = new FakeTimeProvider();
		using var host = Add(new PipelineHostBuilder(Options(dir.Path, 0), time), "p", "normal", gate).Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");

		(await WriteUntilRefused(input, limit: 20).ConfigureAwait(false)).Should().Be(20);
		input.MemoryHeldBytes.Should().Be(0);
		host.MemoryBudget.Should().BeNull();
	}

	[Test]
	public void TheGuardsRefuseAPipelineWithoutAnEstimateAndGuaranteesOverTheBudget()
	{
		var options = Options("never-created", 1000);
		options.Classes["critical"].MemoryGuaranteePerPipelineBytes = 600;
		var builder = new PipelineHostBuilder(options);
		_ = builder.AddPipeline<Item, Item>("unmeasured", "normal", PipelineHostTests.KeepAll, p => p.AddOutput("out", PipelineHostTests.Direct(_ => { })));
		using var gate = new Gate();
		_ = Add(builder, "a", "critical", gate);
		_ = Add(builder, "b", "critical", gate);

		var act = () => builder.Build();
		var message = act.Should().Throw<InvalidOperationException>().Which.Message;

		message.Should().Contain("'unmeasured (input)' has no size estimate");
		message.Should().Contain("memory guarantees of the input channels add up to 1200 bytes, more than the 1000");
	}
}
