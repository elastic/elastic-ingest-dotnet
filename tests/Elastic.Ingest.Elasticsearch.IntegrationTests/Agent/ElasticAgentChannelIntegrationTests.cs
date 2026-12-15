// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.ElasticAgent;
using Elastic.Transport;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.IntegrationTests.Agent;

public record LogLine(string Message, int N);

/// <summary>
/// The channel against a real Filebeat running the <c>http_endpoint</c> input, the input of the Custom HTTP Endpoint Logs integration of Elastic Agent. They need
/// Docker, and are skipped without it. The first run pulls the image.
/// </summary>
[NotInParallel("filebeat")]
public class ElasticAgentChannelIntegrationTests
{
	private static FilebeatContainer? Filebeat;

	[Before(Class)]
	public static async Task Start()
	{
		if (await FilebeatContainer.DockerAvailableAsync())
			Filebeat = await FilebeatContainer.StartAsync();
	}

	[After(Class)]
	public static async Task Stop()
	{
		if (Filebeat is not null)
			await Filebeat.DisposeAsync();
	}

	private static FilebeatContainer Container()
	{
		if (Filebeat is null)
			Skip.Test("Docker is not available");
		return Filebeat!;
	}

	private static ITransport Transport(Uri node) =>
		new DistributedTransport(new TransportConfigurationDescriptor(new SingleNodePool(node)).DisablePing().RequestTimeout(TimeSpan.FromSeconds(30)));

	private static ElasticAgentChannelOptions<LogLine> Options(ITransport transport, string path, string run) =>
		new(transport, (w, e) =>
		{
			w.WriteStartObject();
			w.WriteString("message", e.Message);
			w.WriteNumber("n", e.N);
			w.WriteString("run", run);
			w.WriteEndObject();
		})
		{
			Path = path,
			BufferOptions = { ExportBackoffPeriod = _ => TimeSpan.FromMilliseconds(100), OutboundBufferMaxLifetime = TimeSpan.FromSeconds(1), ExportMaxRetries = 1 }
		};

	// each test writes its own events: the output is shared
	private static string NewRun() => Guid.NewGuid().ToString("N");

	private static async Task<IReadOnlyList<int>> SendAsync(ElasticAgentChannelOptions<LogLine> options, string run, int count)
	{
		using var channel = new ElasticAgentChannel<LogLine>(options);
		for (var i = 0; i < count; i++)
			_ = channel.TryWrite(new LogLine($"line {i}", i));
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
		var events = await Container().EventsAsync(count, TimeSpan.FromSeconds(30));
		return [.. events.Where(e => e.TryGetProperty("run", out var r) && r.GetString() == run).Select(e => e.GetProperty("n").GetInt32()).Order()];
	}

	[Test]
	public async Task EventsReachTheOutputOnceEach()
	{
		var run = NewRun();
		var options = Options(Transport(Container().SecretEndpoint), "/secret", run);
		options.SecretHeader = "X-Secret";
		options.SecretValue = FilebeatContainer.Secret;

		var received = await SendAsync(options, run, 25);

		received.Should().Equal(Enumerable.Range(0, 25), "each event became one document, once");
	}

	[Test]
	public async Task GzipAndTheSignatureOverTheCompressedBytesAreAccepted()
	{
		var run = NewRun();
		var options = Options(Transport(Container().SignedEndpoint), "/signed", run);
		options.Compress = true;
		options.HmacHeader = "X-Sig";
		options.HmacKey = FilebeatContainer.HmacKey;
		options.HmacPrefix = "sha256=";

		var received = await SendAsync(options, run, 25);

		received.Should().Equal(Enumerable.Range(0, 25));
	}

	[Test]
	public async Task AWrongSecretDropsTheEventsAndSaysWhy()
	{
		var run = NewRun();
		var options = Options(Transport(Container().SecretEndpoint), "/secret", run);
		options.SecretHeader = "X-Secret";
		options.SecretValue = "not the secret";
		var statuses = new List<int?>();
		var dropped = 0;
		options.ExportResponseCallback = (r, _) => statuses.Add(r.ApiCallDetails.HttpStatusCode);
		options.ExportMaxRetriesCallback = e => dropped += e.Count;

		var received = await SendAsync(options, run, 3);

		received.Should().BeEmpty();
		statuses.Should().Equal([401], "a request that fails the same way is not repeated");
		dropped.Should().Be(3);
	}

	[Test]
	public async Task ASignatureOverThePlainBodyOfACompressedRequestIsRefused()
	{
		// what the agent verifies is the compressed bytes: this is what a client that signs before it compresses runs into
		var transport = Transport(Container().SignedEndpoint);
		var body = System.Text.Encoding.UTF8.GetBytes("[{\"n\":1}]");
		var plainSignature = "sha256=" + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(FilebeatContainer.HmacKey), body)).ToLowerInvariant();
		using var compressed = new System.IO.MemoryStream();
		using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Fastest, true))
			gzip.Write(body, 0, body.Length);
		var request = new RequestConfiguration
		{
			ContentType = "application/json",
			EnableHttpCompression = false,
			Headers = new System.Collections.Specialized.NameValueCollection { ["Content-Encoding"] = "gzip", ["X-Sig"] = plainSignature }
		};

		var response = await transport.RequestAsync<StringResponse>(new EndpointPath(HttpMethod.POST, "/signed"), PostData.Bytes(compressed.ToArray()), null, request);

		response.ApiCallDetails.HttpStatusCode.Should().Be(401);
	}
}
