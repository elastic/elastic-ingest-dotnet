// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.ElasticAgent;
using Elastic.Transport;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Agent;

public record LogLine(string Message, int N);

/// <summary>The channel for the HTTP endpoint input of Elastic Agent, against a listener that answers as the input does.</summary>
public class ElasticAgentChannelTests
{
	private static ITransport Transport(Uri node, bool compression = false) =>
		new DistributedTransport(new TransportConfigurationDescriptor(new SingleNodePool(node)).DisablePing().EnableHttpCompression(compression).DeadTimeout(TimeSpan.FromMilliseconds(50)));

	private static ElasticAgentChannelOptions<LogLine> Options(ITransport transport, Action<ElasticAgentChannelOptions<LogLine>>? configure = null)
	{
		var options = new ElasticAgentChannelOptions<LogLine>(transport, (w, e) =>
		{
			w.WriteStartObject();
			w.WriteString("message", e.Message);
			w.WriteNumber("n", e.N);
			w.WriteEndObject();
		});
		options.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.Zero;
		options.BufferOptions.OutboundBufferMaxLifetime = TimeSpan.FromSeconds(1);
		configure?.Invoke(options);
		return options;
	}

	private static async Task Send(ElasticAgentChannelOptions<LogLine> options, int count)
	{
		using var channel = new ElasticAgentChannel<LogLine>(options);
		for (var i = 0; i < count; i++)
			_ = channel.TryWrite(new LogLine($"line {i}", i));
		(await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
	}

	private static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();

	[Test]
	public async Task AnExportIsOneJsonArrayWithTheWaitAndTheSecret()
	{
		using var endpoint = new FakeAgentEndpoint();
		var options = Options(Transport(endpoint.Uri), o =>
		{
			o.Path = "ingest";
			o.SecretHeader = "X-Secret";
			o.SecretValue = "s3cret";
		});

		await Send(options, 3);

		var request = endpoint.Requests.Should().ContainSingle().Subject;
		request.Method.Should().Be("POST");
		request.PathAndQuery.Should().Be("/ingest?wait_for_completion_timeout=30s");
		request.Headers["X-Secret"].Should().Be("s3cret");
		request.Headers["Content-Type"].Should().StartWith("application/json");
		using var doc = JsonDocument.Parse(request.Body);
		doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
		doc.RootElement.EnumerateArray().Select(e => e.GetProperty("n").GetInt32()).Should().BeEquivalentTo([0, 1, 2]);
		doc.RootElement[0].GetProperty("message").GetString().Should().Be("line 0");
	}

	[Test]
	public async Task NoWaitMeansNoQuery()
	{
		using var endpoint = new FakeAgentEndpoint();
		var options = Options(Transport(endpoint.Uri), o => o.WaitForCompletionTimeout = null);

		await Send(options, 1);

		endpoint.Requests.Should().ContainSingle().Which.PathAndQuery.Should().Be("/");
	}

	[Test]
	public async Task GzipIsDoneByTheChannelAndTheTransportDoesNotCompressAgain()
	{
		using var endpoint = new FakeAgentEndpoint();
		// the transport would compress too: the channel switches that off for its request
		var options = Options(Transport(endpoint.Uri, compression: true));
		options.Compress.Should().BeTrue("it follows the transport");

		await Send(options, 2);

		var request = endpoint.Requests.Should().ContainSingle().Subject;
		request.Headers["Content-Encoding"].Should().Be("gzip");
		using var gzip = new GZipStream(new MemoryStream(request.Body), CompressionMode.Decompress);
		using var plain = new MemoryStream();
		gzip.CopyTo(plain);
		using var doc = JsonDocument.Parse(plain.ToArray());
		doc.RootElement.GetArrayLength().Should().Be(2);
	}

#pragma warning disable CA5350 // the input offers sha1
	[Test]
	[Arguments(HmacAlgorithm.Sha256, "sha256=", false)]
	[Arguments(HmacAlgorithm.Sha256, "", true)]
	[Arguments(HmacAlgorithm.Sha1, "sha1=", true)]
	public async Task TheSignatureCoversTheBytesTheAgentReceives(HmacAlgorithm algorithm, string prefix, bool compress)
	{
		using var endpoint = new FakeAgentEndpoint();
		var options = Options(Transport(endpoint.Uri), o =>
		{
			o.HmacHeader = "X-Sig";
			o.HmacKey = "k3y";
			o.HmacAlgorithm = algorithm;
			o.HmacPrefix = prefix;
			o.Compress = compress;
		});

		await Send(options, 2);

		var request = endpoint.Requests.Should().ContainSingle().Subject;
		var key = Encoding.UTF8.GetBytes("k3y");
		// the bytes as received: compressed when the request is
		var expected = prefix + Hex(algorithm == HmacAlgorithm.Sha1 ? new HMACSHA1(key).ComputeHash(request.Body) : new HMACSHA256(key).ComputeHash(request.Body));
		request.Headers["X-Sig"].Should().Be(expected);
		request.Headers.ContainsKey("Content-Encoding").Should().Be(compress);
	}

#pragma warning restore CA5350

	[Test]
	[Arguments(503)]
	[Arguments(504)]
	[Arguments(500)]
	[Arguments(429)]
	public async Task AnAnswerThatMayPassIsSentAgain(int status)
	{
		using var endpoint = new FakeAgentEndpoint((_, n) => n == 1 ? (status, "{\"message\":\"later\"}") : (200, "{\"message\": \"success\"}"));
		var gaveUp = new List<LogLine>();
		var options = Options(Transport(endpoint.Uri), o => o.ExportMaxRetriesCallback = e => gaveUp.AddRange(e));

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(2);
		endpoint.Requests.Select(r => r.Body.Length).Distinct().Should().HaveCount(1, "the same page is sent again");
		gaveUp.Should().BeEmpty();
	}

	[Test]
	[Arguments("0")]
	[Arguments("Thu, 01 Jan 1970 00:00:00 GMT")]
	public async Task TheRetryAfterOfTheAgentReplacesTheBackoffOfTheChannel(string retryAfter)
	{
		// the backoff of the channel would wait 30 s: the test only finishes in time when the Retry-After of the agent is the wait
		using var endpoint = new FakeAgentEndpoint(
			(_, n) => n == 1 ? (503, "{\"message\":\"busy\"}") : (200, "{\"message\": \"success\"}"),
			n => n == 1 ? new Dictionary<string, string> { ["Retry-After"] = retryAfter } : null);
		var gaveUp = new List<LogLine>();
		var options = Options(Transport(endpoint.Uri), o =>
		{
			o.BufferOptions.ExportBackoffPeriod = _ => TimeSpan.FromSeconds(30);
			o.ExportMaxRetriesCallback = e => gaveUp.AddRange(e);
		});

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(2);
		gaveUp.Should().BeEmpty();
	}

	[Test]
	public async Task ARetryAfterBeyondTheLongestBackoffGivesTheEventsUpAtOnce()
	{
		using var endpoint = new FakeAgentEndpoint(
			(_, _) => (503, "{\"message\":\"busy\"}"),
			_ => new Dictionary<string, string> { ["Retry-After"] = "120" });
		var gaveUp = new List<LogLine>();
		var options = Options(Transport(endpoint.Uri), o =>
		{
			o.ExportMaxRetriesCallback = e => gaveUp.AddRange(e);
		});
		options.MaxRetryAfter.Should().Be(TimeSpan.FromSeconds(30), "the default");

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(1, "the events are not sent again");
		gaveUp.Should().HaveCount(2);
	}

	[Test]
	public async Task ARetryAfterWithinTheMaximumIsWaitedForAlsoWhenTheBackoffIsShorter()
	{
		using var endpoint = new FakeAgentEndpoint(
			(_, n) => n == 1 ? (503, "{\"message\":\"busy\"}") : (200, "{\"message\": \"success\"}"),
			n => n == 1 ? new Dictionary<string, string> { ["Retry-After"] = "1" } : null);
		var options = Options(Transport(endpoint.Uri)); // the backoff is zero

		var started = DateTimeOffset.UtcNow;
		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(2);
		(DateTimeOffset.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));
	}

	[Test]
	public async Task TheMaximumIsASetting()
	{
		using var endpoint = new FakeAgentEndpoint(
			(_, _) => (503, "{\"message\":\"busy\"}"),
			_ => new Dictionary<string, string> { ["Retry-After"] = "5" });
		var options = Options(Transport(endpoint.Uri), o => o.MaxRetryAfter = TimeSpan.FromSeconds(4));

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(1);
	}

	[Test]
	[Arguments("soon")]
	[Arguments("")]
	public async Task ARetryAfterThatMeansNothingLeavesTheBackoffToTheChannel(string retryAfter)
	{
		using var endpoint = new FakeAgentEndpoint(
			(_, n) => n == 1 ? (503, "{\"message\":\"busy\"}") : (200, "{\"message\": \"success\"}"),
			n => n == 1 ? new Dictionary<string, string> { ["Retry-After"] = retryAfter } : null);
		var options = Options(Transport(endpoint.Uri));

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(2);
	}

	[Test]
	[Arguments(400)]
	[Arguments(401)]
	[Arguments(413)]
	[Arguments(415)]
	public async Task AnAnswerThatWouldFailAgainDropsTheEventsAndSaysSo(int status)
	{
		using var endpoint = new FakeAgentEndpoint((_, _) => (status, "{\"message\":\"no\"}"));
		var gaveUp = new List<LogLine>();
		var statuses = new List<int?>();
		var options = Options(Transport(endpoint.Uri), o =>
		{
			o.ExportMaxRetriesCallback = e => gaveUp.AddRange(e);
			o.ExportResponseCallback = (r, _) => statuses.Add(r.ApiCallDetails.HttpStatusCode);
		});

		await Send(options, 2);

		endpoint.Requests.Count.Should().Be(1, "a request that fails the same way is not repeated");
		gaveUp.Select(l => l.N).Should().BeEquivalentTo([0, 1]);
		statuses.Should().Contain(status);
	}

	[Test]
	public async Task AnEndpointThatIsDownIsRetriedUntilTheRetriesAreSpent()
	{
		// a port that nothing listens on once the endpoint is gone
		int port;
		using (var endpoint = new FakeAgentEndpoint())
			port = endpoint.Port;
		var gone = new Uri($"http://localhost:{port}");
		var gaveUp = new List<LogLine>();
		var options = Options(Transport(gone), o =>
		{
			o.BufferOptions.ExportMaxRetries = 2;
			o.ExportMaxRetriesCallback = e => gaveUp.AddRange(e);
		});

		await Send(options, 1);

		gaveUp.Should().ContainSingle();
	}

	[Test]
	public void ASecretOrASignatureNeedsBothOfItsSettings()
	{
		using var endpoint = new FakeAgentEndpoint();
		var transport = Transport(endpoint.Uri);

		var header = () => new ElasticAgentChannel<LogLine>(Options(transport, o => o.SecretHeader = "X-Secret"));
		var key = () => new ElasticAgentChannel<LogLine>(Options(transport, o => o.HmacKey = "k"));

		header.Should().Throw<ArgumentException>().WithMessage("*SecretHeader and SecretValue*");
		key.Should().Throw<ArgumentException>().WithMessage("*HmacHeader and HmacKey*");
	}
}
