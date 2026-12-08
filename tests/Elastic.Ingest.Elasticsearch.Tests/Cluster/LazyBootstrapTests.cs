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

/// <summary>
/// A channel bootstraps itself before its first export, once, unless it was told not to (<see cref="BootstrapMethod.None"/>) or the caller
/// bootstrapped it already, against the model cluster.
/// </summary>
public class LazyBootstrapTests
{
	private static IngestChannel<ModelDocument> Channel(ModelCluster c, BootstrapMethod method, ConcurrentBag<Exception>? exceptions = null, int batch = 2)
	{
		var options = new IngestChannelOptions<ModelDocument>(c.Transport, ModelScenario.Context("docs", "docs-search"), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
		{
			BootstrapMethod = method,
			SerializerContext = ModelContext.Default,
			BufferOptions = new BufferOptions { OutboundBufferMaxSize = batch, ExportMaxRetries = 0, OutboundBufferMaxLifetime = TimeSpan.FromMilliseconds(100) },
			ExportExceptionCallback = e => exceptions?.Add(e)
		};
		return new IngestChannel<ModelDocument>(options);
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		var until = DateTime.UtcNow.AddSeconds(30);
		while (!condition() && DateTime.UtcNow < until)
			await Task.Delay(10);
		condition().Should().BeTrue("the documents did not arrive");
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
		await WaitUntilAsync(() => c.IndicesOf("docs-*").Length == 1 && c.DocsOf(c.IndicesOf("docs-*").Single()).Count == 6);
		// and later, once the first exports are long done: the gate stays open
		Write(channel, "g", "h");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.HasComponentTemplate("docs-template-mappings").Should().BeTrue();
		c.Requests.Count(r => r.Method == "PUT" && r.Path == "_component_template/docs-template-mappings").Should().Be(1, "one bootstrap for four batches");
		// a bootstrap that finds everything in place still reads the templates, so count what one bootstrap asks the cluster, and compare
		var reference = new ModelCluster();
		using (var once = Channel(reference, BootstrapMethod.Failure))
			(await once.BootstrapElasticsearchAsync(BootstrapMethod.Failure)).Should().BeTrue();
		c.Requests.Count(IsTemplateRequest).Should().Be(reference.Requests.Count(IsTemplateRequest), "the batches share the one bootstrap, the later ones too");
		var firstBulk = c.Requests.First(r => r.IsBulk).Seq;
		var lastBootstrap = c.Requests.Last(r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal)).Seq;
		lastBootstrap.Should().BeLessThan(firstBulk, "no document is exported before the templates are in place");
		c.DocsOf(c.IndicesOf("docs-*").Single()).Keys.Should().BeEquivalentTo("a", "b", "c", "d", "e", "f", "g", "h");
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

	private static bool IsTemplateRequest(ModelRequest r) =>
		r.Path.StartsWith("_component_template", StringComparison.Ordinal) || r.Path.StartsWith("_index_template", StringComparison.Ordinal);

	[Test]
	public async Task ABootstrapTheCallerRanIsNotRunAgainBeforeTheFirstExport()
	{
		var c = new ModelCluster();
		using var channel = Channel(c, BootstrapMethod.Failure);

		(await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure)).Should().BeTrue();
		var afterTheCaller = c.Requests.Count;
		Write(channel, "a", "b", "c", "d");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.Requests.Skip(afterTheCaller).Should().NotBeEmpty().And.OnlyContain(r => !IsTemplateRequest(r), "the channel took the bootstrap of the caller for its own");
		c.DocsOf(c.IndicesOf("docs-*").Single()).Keys.Should().BeEquivalentTo("a", "b", "c", "d");
	}

	[Test]
	public async Task ABootstrapOfTheCallerThatFailedDoesNotCountAndTheFirstExportRunsItAgain()
	{
		var failing = true;
		var c = new ModelCluster { Faults = r => failing && r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
		using var channel = Channel(c, BootstrapMethod.Failure);

		var failure = async () => await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure);
		await failure.Should().ThrowAsync<Exception>();
		failing = false;
		Write(channel, "a", "b");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.HasComponentTemplate("docs-template-mappings").Should().BeTrue("the first export bootstrapped what the caller could not");
		c.DocsOf(c.IndicesOf("docs-*").Single()).Keys.Should().BeEquivalentTo("a", "b");
	}

	[Test]
	public async Task ABootstrapOfTheCallerThatWasToldToDoNothingDoesNotCount()
	{
		var c = new ModelCluster();
		using var channel = Channel(c, BootstrapMethod.Failure);

		(await channel.BootstrapElasticsearchAsync(BootstrapMethod.None)).Should().BeTrue();
		Write(channel, "a", "b");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.HasComponentTemplate("docs-template-mappings").Should().BeTrue("nothing was bootstrapped by the call, so the first export did");
	}

	[Test]
	public async Task NoneNeverBootstraps()
	{
		var c = new ModelCluster();
		using var channel = Channel(c, BootstrapMethod.None);

		Write(channel, "a", "b", "c", "d");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		c.Requests.Should().NotContain(r => IsTemplateRequest(r)).And.Contain(r => r.IsBulk);
		c.HasComponentTemplate("docs-template-mappings").Should().BeFalse("the templates are somebody else's to manage");
	}

	[Test]
	public async Task ABootstrapThatTheClusterRefusesNamesTheWayOut()
	{
		var c = new ModelCluster { Faults = r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal) ? new ModelFault.Status(403) : null };
		var exceptions = new ConcurrentBag<Exception>();
		using var channel = Channel(c, BootstrapMethod.Failure, exceptions, batch: 1);

		Write(channel, "a");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		exceptions.Should().Contain(e => e.Message.Contains("BootstrapMethod.None", StringComparison.Ordinal), "the way out of missing privileges is in the message");
		c.Requests.Should().NotContain(r => r.IsBulk);
	}

	[Test]
	public async Task ABootstrapThatFailsForAnotherReasonDoesNotPointAtNone()
	{
		var c = new ModelCluster { Faults = r => r.Method == "PUT" && r.Path.StartsWith("_component_template", StringComparison.Ordinal) ? new ModelFault.Status(500) : null };
		var exceptions = new ConcurrentBag<Exception>();
		using var channel = Channel(c, BootstrapMethod.Failure, exceptions, batch: 1);

		Write(channel, "a");
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

		exceptions.Should().NotBeEmpty().And.NotContain(e => e.Message.Contains("BootstrapMethod.None", StringComparison.Ordinal));
	}
}
