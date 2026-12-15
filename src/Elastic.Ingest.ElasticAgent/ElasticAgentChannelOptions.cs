// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elastic.Channels;
using Elastic.Transport;

namespace Elastic.Ingest.ElasticAgent;

/// <summary>The hash algorithm of the HMAC signature that the HTTP endpoint input of Elastic Agent checks.</summary>
public enum HmacAlgorithm
{
	/// <summary>HMAC-SHA256, the default of the input.</summary>
	Sha256 = 0,

	/// <summary>HMAC-SHA1.</summary>
	Sha1 = 1
}

/// <summary>
/// Options of an <see cref="ElasticAgentChannel{TEvent}"/>: where the HTTP endpoint input of Elastic Agent (or Filebeat) listens, how the channel
/// authenticates and how it writes an event.
/// </summary>
/// <typeparam name="TEvent">The event the channel accepts.</typeparam>
/// <remarks>
/// The input takes a JSON object, or an array of objects, per request, and makes one document of each. The channel sends one array per exported page of
/// the buffer. Choose the dataset, the pipeline and the other settings in the integration: the client has no say in them.
/// </remarks>
public class ElasticAgentChannelOptions<TEvent> : ChannelOptionsBase<TEvent, StringResponse> where TEvent : class
{
	/// <summary>How long the agent may take to publish what it accepted before it answers <c>504</c>: 30 seconds. See <see cref="WaitForCompletionTimeout"/>.</summary>
	public static readonly TimeSpan DefaultWaitForCompletionTimeout = TimeSpan.FromSeconds(30);

	/// <summary>The longest <c>Retry-After</c> of the agent that the channel waits for: 30 seconds. See <see cref="MaxRetryAfter"/>.</summary>
	public static readonly TimeSpan DefaultMaxRetryAfter = TimeSpan.FromSeconds(30);

	/// <summary>Creates options that write each event with the source generated metadata of <c>System.Text.Json</c>, which needs no reflection.</summary>
	/// <param name="transport">The transport that sends to the agent, configured with one node: <c>new SingleNodePool(new Uri("http://agent:8080"))</c>.</param>
	/// <param name="typeInfo">The metadata of the event type, for example <c>MyJsonContext.Default.LogEvent</c>.</param>
	public ElasticAgentChannelOptions(ITransport transport, JsonTypeInfo<TEvent> typeInfo) : this(
			transport,
			(writer, e) => JsonSerializer.Serialize(writer, e, typeInfo ?? throw new ArgumentNullException(nameof(typeInfo)))
		)
	{ }

	/// <summary>Creates options that write each event with a function of your own, which must write exactly one JSON object.</summary>
	/// <param name="transport">The transport that sends to the agent, configured with one node.</param>
	/// <param name="eventWriter">Writes one event as a JSON object.</param>
	public ElasticAgentChannelOptions(ITransport transport, Action<Utf8JsonWriter, TEvent> eventWriter)
	{
		Transport = transport ?? throw new ArgumentNullException(nameof(transport));
		EventWriter = eventWriter ?? throw new ArgumentNullException(nameof(eventWriter));
		Compress = transport.Configuration.EnableHttpCompression == true;
	}

	/// <summary>The transport that sends to the agent.</summary>
	public ITransport Transport { get; }

	/// <summary>Writes one event as a JSON object.</summary>
	public Action<Utf8JsonWriter, TEvent> EventWriter { get; set; }

	/// <summary>The URL path that the input listens on, the <c>url</c> setting of the integration. <c>/</c> by default.</summary>
	public string Path { get; set; } = "/";

	/// <summary>The HTTP method that the input accepts, the <c>method</c> setting of the integration. <see cref="HttpMethod.POST"/> by default.</summary>
	public HttpMethod Method { get; set; } = HttpMethod.POST;

	/// <summary>
	/// How long the agent waits to publish what it accepted before it answers, which makes a <c>200</c> mean that the events reached the output of the
	/// agent and not only that it read them. A page that the agent could not publish in time answers <c>504</c> and is sent again, so delivery is at least once.
	/// <see cref="DefaultWaitForCompletionTimeout"/> by default. <c>null</c> sends no such wait: a <c>200</c> then says that the agent accepted the request.
	/// </summary>
	/// <remarks>
	/// The agent answers when its queue is flushed to the output, which takes about as long as the flush interval of that queue (10 seconds by default). The
	/// request timeout of the channel is this wait plus 15 seconds.
	/// </remarks>
	public TimeSpan? WaitForCompletionTimeout { get; set; } = DefaultWaitForCompletionTimeout;

	/// <summary>
	/// The longest <c>Retry-After</c> that the channel waits for. An answer that is retried and carries a <c>Retry-After</c> (seconds or an HTTP date) makes the channel
	/// wait that long instead of its <see cref="Channels.BufferOptions.ExportBackoffPeriod"/>; one longer than this is not waited for: the events are given up at once and
	/// <see cref="ChannelOptionsBase{TEvent,TResponse}.ExportMaxRetriesCallback"/> gets them. <see cref="DefaultMaxRetryAfter"/> by default, and it only applies to an agent that sends the header.
	/// </summary>
	public TimeSpan MaxRetryAfter { get; set; } = DefaultMaxRetryAfter;

	/// <summary>
	/// Compress the request with gzip, which the input accepts. The transport's <c>EnableHttpCompression</c> by default. The channel compresses the page itself and
	/// switches the compression of the transport off for the request, so that an HMAC signature covers the bytes that the agent receives.
	/// </summary>
	public bool Compress { get; set; }

	/// <summary>The header that carries the shared secret, the <c>secret.header</c> setting of the integration. Set it with <see cref="SecretValue"/>.</summary>
	public string? SecretHeader { get; set; }

	/// <summary>The value of the shared secret, the <c>secret.value</c> setting of the integration.</summary>
	public string? SecretValue { get; set; }

	/// <summary>The header that carries the HMAC signature, the <c>hmac.header</c> setting of the integration. Set it with <see cref="HmacKey"/>.</summary>
	public string? HmacHeader { get; set; }

	/// <summary>The key of the HMAC signature, the <c>hmac.key</c> setting of the integration.</summary>
	public string? HmacKey { get; set; }

	/// <summary>The hash algorithm of the signature, the <c>hmac.type</c> setting of the integration. <see cref="HmacAlgorithm.Sha256"/> by default.</summary>
	public HmacAlgorithm HmacAlgorithm { get; set; }

	/// <summary>The text in front of the signature, the <c>hmac.prefix</c> setting of the integration, such as <c>sha256=</c>. Empty by default.</summary>
	public string HmacPrefix { get; set; } = string.Empty;
}
