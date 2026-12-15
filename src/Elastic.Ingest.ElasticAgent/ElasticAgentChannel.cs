// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels;
using Elastic.Channels.Buffers;
using Elastic.Channels.Diagnostics;
using Elastic.Transport;

namespace Elastic.Ingest.ElasticAgent;

/// <summary>
/// A buffered channel that sends events to the HTTP endpoint input of Elastic Agent (the Custom HTTP Endpoint Logs integration) or of Filebeat.
/// </summary>
/// <typeparam name="TEvent">The event the channel accepts.</typeparam>
/// <remarks>
/// <para>
/// Each export is one request whose body is a JSON array of the events of a page of the buffer, the form the input documents. A <c>2xx</c> answer ends
/// the export. A request that failed in transit, timed out, or got <c>408</c>, <c>429</c> or a <c>5xx</c> answer (the agent answers <c>503</c> when it holds too
/// many bytes and <c>504</c> when it could not publish in time) is sent again with the backoff of <see cref="BufferOptions"/>. Any other answer (a wrong secret
/// or signature, an unaccepted content type or a body the input cannot read) says the same request would fail again: its events are dropped, and
/// <see cref="ChannelOptionsBase{TEvent,TResponse}.ExportMaxRetriesCallback"/> receives them. Set <c>ExportResponseCallback</c> to see why.
/// </para>
/// <para>
/// The agent has no answer per event, so a retried page may publish an event twice when the first answer was lost: delivery is at least once.
/// </para>
/// </remarks>
public class ElasticAgentChannel<TEvent> : BufferedChannelBase<ElasticAgentChannelOptions<TEvent>, TEvent, StringResponse> where TEvent : class
{
	private static readonly ArraySegment<TEvent> NoEvents = new(Array.Empty<TEvent>());

	/// <inheritdoc cref="ElasticAgentChannel{TEvent}"/>
	public ElasticAgentChannel(ElasticAgentChannelOptions<TEvent> options) : this(options, null)
	{ }

	/// <inheritdoc cref="ElasticAgentChannel{TEvent}"/>
	public ElasticAgentChannel(ElasticAgentChannelOptions<TEvent> options, ICollection<IChannelCallbacks<TEvent, StringResponse>>? callbackListeners) : base(
			Validate(options),
			callbackListeners
		)
	{
		var timeout = options.WaitForCompletionTimeout;
		PathAndQuery = timeout is { } wait ? $"{Normalize(options.Path)}?wait_for_completion_timeout={Format(wait)}" : Normalize(options.Path);
		// the wait is part of the request, so the transport must not give up before the agent has answered
		RequestTimeout = timeout is { } w ? w + TimeSpan.FromSeconds(15) : null;
	}

	private string PathAndQuery { get; }

	private TimeSpan? RequestTimeout { get; }

	/// <inheritdoc />
	protected override TimeSpan DrainRequestTimeout => RequestTimeout ?? base.DrainRequestTimeout;

	private static ElasticAgentChannelOptions<TEvent> Validate(ElasticAgentChannelOptions<TEvent> options)
	{
		options = options ?? throw new ArgumentNullException(nameof(options));
		if ((options.SecretHeader is null) != (options.SecretValue is null))
			throw new ArgumentException("SecretHeader and SecretValue are set together.", nameof(options));
		if ((options.HmacHeader is null) != (options.HmacKey is null))
			throw new ArgumentException("HmacHeader and HmacKey are set together.", nameof(options));
		return options;
	}

	private static string Normalize(string path) => string.IsNullOrEmpty(path) ? "/" : path[0] == '/' ? path : "/" + path;

	// the input reads h, m and s
	private static string Format(TimeSpan wait)
	{
		var seconds = Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds));
		return seconds.ToString(CultureInfo.InvariantCulture) + "s";
	}

	/// <inheritdoc />
	protected override async Task<StringResponse> ExportAsync(ArraySegment<TEvent> buffer, CancellationToken ctx = default)
	{
		var body = Serialize(buffer);
		var headers = new NameValueCollection();
		var options = Options;
		if (options.Compress)
		{
			body = Gzip(body);
			headers.Add("Content-Encoding", "gzip");
		}
		if (options.SecretHeader is { } secretHeader)
			headers.Add(secretHeader, options.SecretValue);
		// signed last: the agent checks the bytes as it received them, which are the compressed ones
		if (options.HmacHeader is { } hmacHeader)
			headers.Add(hmacHeader, options.HmacPrefix + Sign(body, options));

		var local = new RequestConfiguration
		{
			ContentType = "application/json",
			Accept = "application/json",
			Headers = headers,
			EnableHttpCompression = false,
			RequestTimeout = RequestTimeout,
			// the transport parses no response headers by default
			ResponseHeadersToParse = RetryAfterHeader
		};
		return await options
			.Transport
			.RequestAsync<StringResponse>(new EndpointPath(options.Method, PathAndQuery), PostData.Bytes(body), null, local, ctx)
			.ConfigureAwait(false);
	}

	private byte[] Serialize(ArraySegment<TEvent> buffer)
	{
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartArray();
			foreach (var e in buffer)
				Options.EventWriter(writer, e);
			writer.WriteEndArray();
		}
		return stream.ToArray();
	}

	private static byte[] Gzip(byte[] body)
	{
		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
			gzip.Write(body, 0, body.Length);
		return output.ToArray();
	}

	private static string Sign(byte[] body, ElasticAgentChannelOptions<TEvent> options)
	{
		var key = Encoding.UTF8.GetBytes(options.HmacKey!);
#pragma warning disable CA5350 // the input offers sha1 next to sha256: the integration decides, not the client
		using HMAC hmac = options.HmacAlgorithm == HmacAlgorithm.Sha1 ? new HMACSHA1(key) : new HMACSHA256(key);
#pragma warning restore CA5350
		var hash = hmac.ComputeHash(body);
		var hex = new StringBuilder(hash.Length * 2);
		foreach (var b in hash)
			_ = hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
		return hex.ToString();
	}

	/// <inheritdoc />
	protected override ArraySegment<TEvent> RetryBuffer(StringResponse response, ArraySegment<TEvent> currentBuffer, IWriteTrackingBuffer statistics)
	{
		var details = response.ApiCallDetails;
		if (details.HasSuccessfulStatusCode)
			return NoEvents;
		// The agent asks for more time than this channel would ever wait (its longest backoff): sending the events again later would not be
		// the same retry, so they are given up on and reported at once, instead of the export sitting on them.
		if (IsRetryable(details) && !(RetryAfter(details) is { } wait && wait > LongestBackoff()))
			return currentBuffer;

		// the same request would fail again: say that the events are given up
		Options.ExportMaxRetriesCallback?.Invoke(currentBuffer);
		return NoEvents;
	}

	/// <summary>The <c>Retry-After</c> of the agent when it sent one, otherwise the backoff of the channel.</summary>
	protected override TimeSpan ExportBackoff(int attempt, StringResponse? response) =>
		response is not null && RetryAfter(response.ApiCallDetails) is { } wait ? wait : base.ExportBackoff(attempt, response);

	private static readonly HeadersList RetryAfterHeader = new(new[]
	{
		"Retry-After"
	});

	private TimeSpan LongestBackoff()
	{
		var longest = TimeSpan.Zero;
		for (var i = 0; i < Options.BufferOptions.ExportMaxRetries; i++)
		{
			var period = Options.BufferOptions.ExportBackoffPeriod(i);
			if (period > longest)
				longest = period;
		}
		return longest;
	}

	// Retry-After is a number of seconds or an HTTP date (RFC 9110). Anything else is ignored: the backoff of the channel applies.
	private TimeSpan? RetryAfter(ApiCallDetails details)
	{
		if (!details.TryGetHeader("Retry-After", out var values))
			return null;
		var value = values.FirstOrDefault()?.Trim();
		if (string.IsNullOrEmpty(value))
			return null;
		if (long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
			return seconds > (long)TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
		if (
			DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date)
		)
		{
			var wait = date - Options.BufferOptions.TimeProvider.GetUtcNow();
			return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
		}
		return null;
	}

	// No status: the request never got an answer (a refused connection, a timeout, a node marked dead).
	private static bool IsRetryable(ApiCallDetails details) => details.HttpStatusCode is not { } status || status is 408 or 429 || status >= 500;
}
