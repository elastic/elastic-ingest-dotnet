// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Tests;
using Elastic.Ingest.ElasticAgent;
using Elastic.Transport;
using Elastic.Transport.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

public record AgentLine(string Message);

[JsonSerializable(typeof(AgentLine))]
public partial class AgentJson : JsonSerializerContext;

/// <summary>The options of the channel for the HTTP endpoint input of Elastic Agent, read from configuration and registered with the container.</summary>
public class ElasticAgentConfigurationTests
{
	private static IConfiguration Section(params (string Key, string Value)[] values) =>
		new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"Elastic:{v.Key}", v => (string?)v.Value)).Build().GetSection("Elastic");

	private static ElasticAgentChannelOptions<AgentLine> Options() =>
		new(Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways())), AgentJson.Default.AgentLine);

	[Test]
	public void EveryKeyIsRead()
	{
		var options = Options();

		var drain = ElasticAgentChannelConfiguration.Read(
			Section(
				("Path", "/ingest"),
				("Method", "put"),
				("WaitForCompletionTimeout", "00:00:20"),
				("MaxRetryAfter", "00:01:00"),
				("Compress", "true"),
				("SecretHeader", "X-Secret"),
				("SecretValue", "s"),
				("HmacHeader", "X-Sig"),
				("HmacKey", "k"),
				("HmacAlgorithm", "sha1"),
				("HmacPrefix", "sha1="),
				("ExportMaxRetries", "7"),
				("DrainTimeout", "00:00:05")
			),
			options
		);

		_ = options.Path.Should().Be("/ingest");
		_ = options.Method.Should().Be(HttpMethod.PUT);
		_ = options.WaitForCompletionTimeout.Should().Be(TimeSpan.FromSeconds(20));
		_ = options.MaxRetryAfter.Should().Be(TimeSpan.FromMinutes(1));
		_ = options.Compress.Should().BeTrue();
		_ = options.SecretHeader.Should().Be("X-Secret");
		_ = options.SecretValue.Should().Be("s");
		_ = options.HmacHeader.Should().Be("X-Sig");
		_ = options.HmacKey.Should().Be("k");
		_ = options.HmacAlgorithm.Should().Be(HmacAlgorithm.Sha1);
		_ = options.HmacPrefix.Should().Be("sha1=");
		_ = options.BufferOptions.ExportMaxRetries.Should().Be(7);
		_ = drain.Should().Be(TimeSpan.FromSeconds(5));
	}

	[Test]
	public void AZeroWaitMeansNoWait()
	{
		var options = Options();
		_ = options.WaitForCompletionTimeout.Should().NotBeNull("the default");

		_ = ElasticAgentChannelConfiguration.Read(Section(("WaitForCompletionTimeout", "00:00:00")), options);

		_ = options.WaitForCompletionTimeout.Should().BeNull();
	}

	[Test]
	[Arguments("Method", "DELETE")]
	[Arguments("Method", "PATCH")]
	[Arguments("HmacAlgorithm", "md5")]
	[Arguments("WaitForCompletionTimeout", "soon")]
	[Arguments("Compress", "maybe")]
	[Arguments("ExportMaxRetries", "many")]
	public void AValueThatDoesNotParseNamesTheKey(string key, string value)
	{
		var read = () => ElasticAgentChannelConfiguration.Read(Section((key, value)), Options());

		_ = read.Should().Throw<InvalidOperationException>().WithMessage($"*'{value}' for {key}*");
	}

	[Test]
	public void AnUnknownKeyIsAnErrorAndTheMessageListsTheKeysOfTheAgentToo()
	{
		var read = () => ElasticAgentChannelConfiguration.Read(Section(("SecretHeadr", "X")), Options());

		_ = read.Should().Throw<InvalidOperationException>().WithMessage("*SecretHeadr*ExportMaxRetries*SecretHeader*");
	}

	[Test]
	public void OneSectionCanHoldTheTransportTheChannelAndTheAgent()
	{
		var section = Section(("Uri", "http://agent:8080"), ("RequestTimeout", "00:00:07"), ("SecretHeader", "X-Secret"), ("SecretValue", "s"), ("ExportMaxRetries", "4"));

		var transport = section.ToTransportConfiguration(ElasticAgentChannelConfiguration.Keys);
		var options = Options();
		_ = ElasticAgentChannelConfiguration.Read(section, options, allowOtherKeys: true);

		_ = ((ITransportConfiguration)transport).RequestTimeout.Should().Be(TimeSpan.FromSeconds(7));
		_ = options.SecretHeader.Should().Be("X-Secret");
		_ = options.BufferOptions.ExportMaxRetries.Should().Be(4);
		// the transport's own reader does not know the keys of the agent
		var strict = () => section.ToTransportConfiguration();
		_ = strict.Should().Throw<InvalidOperationException>().WithMessage("*SecretHeader*");
	}

	private static ITransport SlowTransport(TimeSpan takes) =>
		Cluster.CreateClient(v => v.ClientCalls(c => c.SucceedAlways().ReturnResponse("{}").Takes(takes)));

	// not full, and it waits an hour: only a drain or a dispose sends it
	private static void BatchThatOnlyADrainSends(ElasticAgentChannelOptions<AgentLine> options)
	{
		options.BufferOptions.OutboundBufferMaxSize = 100;
		options.BufferOptions.OutboundBufferMaxLifetime = TimeSpan.FromHours(1);
		options.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(1);
	}

	[Test]
	public async System.Threading.Tasks.Task ARegisteredChannelTakesItsOptionsFromTheSectionAndDrainsWhenTheContainerIsDisposed()
	{
		var abandoned = new System.Collections.Generic.List<long>();
		var responses = 0;
		ElasticAgentChannelOptions<AgentLine>? seen = null;
		var services = new ServiceCollection();
		_ = services.AddSingleton(SlowTransport(TimeSpan.FromMilliseconds(500)));
		_ = services.AddElasticAgentChannel(
			AgentJson.Default.AgentLine,
			Section(("Path", "/ingest"), ("SecretHeader", "X-Secret"), ("SecretValue", "s"), ("DisableLogging", "true")),
			(_, o) =>
			{
				seen = o;
				BatchThatOnlyADrainSends(o);
				o.ItemsAbandonedCallback = abandoned.Add;
				o.ExportResponseCallback = (_, _) => System.Threading.Interlocked.Increment(ref responses);
			},
			drainTimeout: TimeSpan.FromSeconds(30)
		);
		var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<ElasticAgentChannel<AgentLine>>();
		for (var i = 0; i < 3; i++)
			_ = channel.TryWrite(new AgentLine("x")).Should().BeTrue();

		await System.Threading.Tasks.Task.Run(provider.Dispose).WaitAsync(TimeSpan.FromSeconds(60));

		_ = seen!.Path.Should().Be("/ingest");
		_ = seen.SecretHeader.Should().Be("X-Secret");
		_ = responses.Should().Be(1, "the batch was exported before the channel was disposed");
		_ = abandoned.Should().BeEmpty("the drain waited for what the channel accepted");
	}

	[Test]
	public async System.Threading.Tasks.Task WithoutADrainTimeoutDisposingTheContainerLosesWhatWasNotExported()
	{
		var abandoned = new System.Collections.Generic.List<long>();
		var services = new ServiceCollection();
		_ = services.AddSingleton(SlowTransport(TimeSpan.FromSeconds(10)));
		_ = services.AddElasticAgentChannel(
			AgentJson.Default.AgentLine,
			Section(("DisableLogging", "true")),
			(_, o) =>
			{
				BatchThatOnlyADrainSends(o);
				o.ItemsAbandonedCallback = abandoned.Add;
			},
			drainTimeout: TimeSpan.Zero
		);
		var provider = services.BuildServiceProvider();
		var channel = provider.GetRequiredService<ElasticAgentChannel<AgentLine>>();
		for (var i = 0; i < 3; i++)
			_ = channel.TryWrite(new AgentLine("x")).Should().BeTrue();

		await System.Threading.Tasks.Task.Run(provider.Dispose).WaitAsync(TimeSpan.FromSeconds(60));

		_ = abandoned.Should().Equal([3L]);
	}

	[Test]
	public void ABadSectionFailsWhenTheChannelIsRegistered()
	{
		var bad = () => new ServiceCollection().AddElasticAgentChannel(AgentJson.Default.AgentLine, Section(("Methd", "POST")));

		_ = bad.Should().Throw<InvalidOperationException>().WithMessage("*Methd*");
	}
}
