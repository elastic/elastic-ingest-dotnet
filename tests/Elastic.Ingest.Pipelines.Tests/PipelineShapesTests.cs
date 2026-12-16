// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels.DiskSpooling;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core;

namespace Elastic.Ingest.Pipelines.Tests;

/// <summary>Every shape of pipeline is one host: in, map, out; in, filter, out; in, out; and out alone.</summary>
public class PipelineShapesTests
{
	private static async Task<int[]> Run(Func<PipelineHost, Task> write, Action<PipelineHostBuilder, Action<ScriptedChannel>> declare)
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? seen = null;
		var builder = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time);
		declare(builder, c => seen = c);
		using var host = builder.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		await write(host).ConfigureAwait(false);
		await host.StopAsync(default).ConfigureAwait(false);
		return seen!.SeenByCompletedExports().OrderBy(i => i).ToArray();
	}

	[Test]
	public async Task InMapOut()
	{
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline("p", "normal", Processors.Map<Item, Item>(i => new Item(i.Id + 100)), p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(Enumerable.Range(100, 10));
	}

	[Test]
	public async Task InFilterOut()
	{
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline("p", "normal", Processors.Filter<Item>(i => i.Id % 2 == 0), p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(0, 2, 4, 6, 8);
	}

	[Test]
	public async Task InOut()
	{
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline("p", "normal", Processors.Identity<Item>(), p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(Enumerable.Range(0, 10));
	}

	[Test]
	public async Task InLinqOut()
	{
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline<Item, Item>("p", "normal", batch => batch.Where(i => i.Id % 3 == 0).Select(i => new Item(i.Id + 1)), p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(1, 4, 7, 10);
	}

	[Test]
	public async Task InSplitAndGroupOut()
	{
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline<Item, Item>("p", "normal",
				batch => batch.Where(i => i.Id < 3).SelectMany(i => new[] { new Item(i.Id * 10), new Item(i.Id * 10 + 1) }),
				p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(0, 1, 10, 11, 20, 21);
	}

	[Test]
	public async Task InSpanFilterThenLinqOut()
	{
		var chain = Processors.Filter<Item>(i => i.Id >= 5).Then(Processors.Linq<Item, Item>(b => b.Select(i => new Item(i.Id * 10))));
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline("p", "normal", chain, p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(50, 60, 70, 80, 90);
	}

	[Test]
	public async Task OutAlone()
	{
		var seen = await Run(
			host => host.GetOutputPipeline<Item>("o").WriteAsync(Enumerable.Range(0, 10).Select(i => new Item(i)).ToArray()).AsTask(),
			(b, got) => b.AddOutputPipeline<Item>("o", "normal", p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(Enumerable.Range(0, 10));
	}

	[Test]
	public async Task AChainIsOneProcessorAndCostsNoHop()
	{
		var chain = Processors.Filter<Item>(i => i.Id >= 5).Then(Processors.Map<Item, Item>(i => new Item(i.Id * 10)));
		var seen = await Run(
			host => Write(host.Get<Item, Item>("p")),
			(b, got) => b.AddPipeline("p", "normal", chain, p => p.AddOutput("out", PipelineHostTests.Direct(got)))).ConfigureAwait(false);
		seen.Should().Equal(50, 60, 70, 80, 90);
	}

	[Test]
	public async Task ManyShapesShareOneHostAndItsBudgets()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		ScriptedChannel? a = null, b = null, c = null, d = null;
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddPipeline("map", "critical", Processors.Map<Item, Item>(i => new Item(i.Id + 1000)), p => p.AddOutput("out", PipelineHostTests.Direct(x => a = x)))
			.AddPipeline("filter", "normal", Processors.Filter<Item>(i => i.Id < 5), p => p.AddOutput("out", PipelineHostTests.Direct(x => b = x)))
			.AddPipeline("plain", "bulk", Processors.Identity<Item>(), p => p.AddOutput("out", PipelineHostTests.Direct(x => c = x)))
			.AddOutputPipeline<Item>("sink", "bulk", p => p.AddOutput("out", PipelineHostTests.Direct(x => d = x)))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);
		await Write(host.Get<Item, Item>("map")).ConfigureAwait(false);
		await Write(host.Get<Item, Item>("filter")).ConfigureAwait(false);
		await Write(host.Get<Item, Item>("plain")).ConfigureAwait(false);
		await host.GetOutputPipeline<Item>("sink").WriteAsync([new Item(1), new Item(2)]).ConfigureAwait(false);
		await host.StopAsync(default).ConfigureAwait(false);

		a!.SeenByCompletedExports().Should().HaveCount(10);
		b!.SeenByCompletedExports().Should().HaveCount(5);
		c!.SeenByCompletedExports().Should().HaveCount(10);
		d!.SeenByCompletedExports().Should().HaveCount(2);
		host.Pipelines.Should().HaveCount(4);
	}

	[Test]
	public async Task AnOutputAloneSendsWhatAnEarlierRunLeftInItsSpoolWithoutAnythingBeingWritten()
	{
		using var dir = new PipelineHostTests.TempDir();
		var time = new FakeTimeProvider();
		DiskSpool? firstSpool = null;
		var first = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddOutputPipeline<Item>("o", "normal", p => p.AddOutput("out", PipelineHostTests.Spooled((_, s) => firstSpool = s, (_, _) => Task.FromResult(new SpoolResponse { Failed = true })), spooled: true))
			.Build();
		await first.StartAsync(default).ConfigureAwait(false);
		await first.GetOutputPipeline<Item>("o").WriteAsync(Enumerable.Range(0, 12).Select(i => new Item(i)).ToArray()).ConfigureAwait(false);
		await PipelineHostTests.Eventually(() => firstSpool!.Statistics.AppendedRecords == 12, "on disk", time).ConfigureAwait(false);
		first.Dispose();

		var delivered = new ConcurrentBag<int>();
		using var host = new PipelineHostBuilder(PipelineHostTests.HostOptions(dir.Path), time)
			.AddOutputPipeline<Item>("o", "normal", p => p.AddOutput("out", PipelineHostTests.Spooled((_, _) => { }, (ids, _) =>
			{
				foreach (var id in ids)
					delivered.Add(id);
				return Task.FromResult(new SpoolResponse());
			}), spooled: true))
			.Build();
		await host.StartAsync(default).ConfigureAwait(false);

		await PipelineHostTests.Eventually(() => delivered.Distinct().Count() == 12, "the leftovers were sent", time).ConfigureAwait(false);
	}

	private static async Task Write(Pipeline<Item, Item> input)
	{
		for (var i = 0; i < 10; i++)
			_ = await input.WaitToWriteAsync(new Item(i)).ConfigureAwait(false);
	}
}
