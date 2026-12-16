// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Pipelines;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>What a pipeline does with time, on a clock the test owns: nothing here sleeps, and nothing happens until the clock moves.</summary>
public class PipelineClockTests
{
	[Test]
	public async Task ABatchUnderTheSizeWaitsForItsAgeOnTheClockAndIsProcessedWhenItIsUp()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new RecordingTimeProvider();
		ScriptedChannel? output = null;
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", PipelineHostTests.KeepAll, p => p
				.AddOutput("out", PipelineHostTests.Direct(c => output = c))
				.ConfigureInput(i =>
				{
					i.BufferOptions.OutboundBufferMaxSize = 100;
					i.BufferOptions.OutboundBufferMaxLifetime = TimeSpan.FromSeconds(30);
				}))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");

		for (var i = 0; i < 3; i++)
			input.TryWrite(new Item(i)).Should().BeTrue();
		await PipelineHostTests.Eventually(() => time.Arms >= 1, "the flush timer of the batch is armed", time).ConfigureAwait(false);
		input.ProcessedBatches.Should().Be(0, "three events are under the size of 100 and the clock has not moved");

		time.Advance(TimeSpan.FromSeconds(29));
		input.ProcessedBatches.Should().Be(0, "29 seconds of a 30 second lifetime");

		time.Advance(TimeSpan.FromSeconds(2));
		await PipelineHostTests.Eventually(() => input.ProcessedBatches == 1, "the batch is processed when its age is up", time).ConfigureAwait(false);
		await PipelineHostTests.Eventually(() => output!.SeenByCompletedExports().Length == 3, "and its output got the events", time).ConfigureAwait(false);
		input.ProcessedEvents.Should().Be(3);
	}

	[Test]
	public async Task ProcessingTimeIsMeasuredOnTheClockOfTheHost()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? output = null;
		// every batch costs 7 ms of the clock, and the pipeline is told nothing: it reads the clock
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddPipeline<Item, Item>("p", "normal", (input, result) =>
			{
				time.Advance(TimeSpan.FromMilliseconds(7));
				PipelineHostTests.KeepAll(input, result);
			}, p => p
				.AddOutput("out", PipelineHostTests.Direct(c => output = c))
				.ConfigureInput(i => i.BufferOptions.OutboundBufferMaxSize = 5))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		var input = host.Get<Item, Item>("p");

		for (var i = 0; i < 15; i++)
			input.TryWrite(new Item(i)).Should().BeTrue();
		await PipelineHostTests.Settled(() => input.ProcessedBatches == 3, "three batches of five").ConfigureAwait(false);

		input.ProcessingTime.Should().Be(TimeSpan.FromMilliseconds(21));
		await PipelineHostTests.Eventually(() => output!.SeenByCompletedExports().Length == 15, "delivered", time).ConfigureAwait(false);
	}
}
