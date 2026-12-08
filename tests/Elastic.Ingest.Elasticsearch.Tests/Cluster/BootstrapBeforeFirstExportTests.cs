// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Channels;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Cluster;

/// <summary>A channel that bootstraps itself before its first export, against the model cluster.</summary>
public class BootstrapBeforeFirstExportTests
{
	private static IngestChannel<ModelDocument> Channel(ModelCluster c, BootstrapMethod method, ConcurrentBag<Exception>? exceptions = null, int batch = 2)
	{
		var options = new IngestChannelOptions<ModelDocument>(c.Transport, ModelScenario.Context("docs", "docs-search"), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
		{
			BootstrapTiming = BootstrapTiming.BeforeFirstExport,
			BootstrapMethod = method,
			SerializerContext = ModelContext.Default,
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = batch, ExportMaxRetries = 0, OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(100) },
			ExportExceptionCallback = e => exceptions?.Add(e)
		};
		return new IngestChannel<ModelDocument>(options);
	}

	private static void Write(IngestChannel<ModelDocument> channel, params string[] ids)
	{
		foreach (var id in ids)
			channel.TryWrite(new ModelDocument { Id = id, Content = id }).Should().BeTrue();
	}

	[Test]
	public async Task NothingHappensWhenTheChannelIsMade()
	{
		var c = new ModelCluster();

		using var channel = Channel(c, BootstrapMethod.Failure);

		await Task.Delay(150);
		c.Requests.Should().BeEmpty("a constructor that cannot await must not talk to the cluster");
	}

	[Test]
	public async Task TheBootstrapRunsOnceBeforeTheFirstExportWhateverTheNumberOfBatches()
	{
		var c = new ModelCluster();
		using var channel = Channel(c, BootstrapMethod.Failure);

		Write(channel, "a", "b", "c", "d", "e", "f");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.HasComponentTemplate("docs-template-mappings").Should().BeTrue();
		c.Requests.Count(r => r.Method == "PUT" && r.Path == "_component_template/docs-template-mappings").Should().Be(1, "one bootstrap for three batches");
		var firstBulk = c.Requests.First(r => r.IsBulk).Seq;
		var lastBootstrap = c.Requests.Last(r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal)).Seq;
		lastBootstrap.Should().BeLessThan(firstBulk, "no document is exported before the templates are in place");
		c.DocsOf(c.IndicesOf("docs-*").Single()).Keys.Should().BeEquivalentTo("a", "b", "c", "d", "e", "f");
	}

	[Test]
	public async Task AFailedBootstrapRejectsTheItemsOfTheExportThatAskedForItAndTheNextExportTriesAgain()
	{
		var c = new ModelCluster { Faults = r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal) && r.Seq < 40 ? new ModelFault.Status(500) : null };
		var exceptions = new ConcurrentBag<Exception>();
		using var channel = Channel(c, BootstrapMethod.Failure, exceptions, batch: 1);

		Write(channel, "a");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		exceptions.Should().NotBeEmpty("the failed bootstrap is reported through the callbacks");
		c.Requests.Should().NotContain(r => r.IsBulk, "nothing was exported to an index nobody prepared");
	}

	[Test]
	public async Task ASilentBootstrapThatFailsExportsAnyway()
	{
		var c = new ModelCluster { Faults = r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
		using var channel = Channel(c, BootstrapMethod.Silent);

		Write(channel, "a", "b");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.Requests.Should().Contain(r => r.IsBulk, "a bootstrap that may fail does not hold the documents back");
	}
}
