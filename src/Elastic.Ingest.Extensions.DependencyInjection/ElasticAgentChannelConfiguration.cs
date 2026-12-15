// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Ingest.ElasticAgent;
using Microsoft.Extensions.Configuration;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>
/// Reads the options of an <see cref="ElasticAgentChannel{TEvent}"/> from an <see cref="IConfiguration"/> section by hand, without reflection, and rejects an unknown
/// key or a value that does not parse, like <see cref="IngestChannelConfiguration"/>, whose keys it reads too.
/// </summary>
/// <remarks>
/// The keys of the agent are <c>Path</c>, <c>Method</c>, <c>WaitForCompletionTimeout</c> (a time span, <c>00:00:00</c> for none), <c>MaxRetryAfter</c> (a time span), <c>Compress</c>,
/// <c>SecretHeader</c>, <c>SecretValue</c>, <c>HmacHeader</c>, <c>HmacKey</c>, <c>HmacAlgorithm</c> (<c>Sha256</c> or <c>Sha1</c>) and <c>HmacPrefix</c>. They follow the keys of
/// <see cref="IngestChannelConfiguration.Keys"/>, which are the buffer options, <c>DrainTimeout</c> and <c>DisableLogging</c>. Keep the secret and the key out of the file:
/// see how the transport's documentation keeps an API key out of it.
/// </remarks>
public static class ElasticAgentChannelConfiguration
{
	private static readonly string[] AgentKeys =
	[
		nameof(ElasticAgentChannelOptions<object>.Path),
		nameof(ElasticAgentChannelOptions<object>.Method),
		nameof(ElasticAgentChannelOptions<object>.WaitForCompletionTimeout),
		nameof(ElasticAgentChannelOptions<object>.MaxRetryAfter),
		nameof(ElasticAgentChannelOptions<object>.Compress),
		nameof(ElasticAgentChannelOptions<object>.SecretHeader),
		nameof(ElasticAgentChannelOptions<object>.SecretValue),
		nameof(ElasticAgentChannelOptions<object>.HmacHeader),
		nameof(ElasticAgentChannelOptions<object>.HmacKey),
		nameof(ElasticAgentChannelOptions<object>.HmacAlgorithm),
		nameof(ElasticAgentChannelOptions<object>.HmacPrefix)
	];

	/// <summary>The keys of the options of the channel a section may hold: the keys of <see cref="IngestChannelConfiguration.Keys"/> and those of the agent.</summary>
	public static IReadOnlyCollection<string> Keys { get; } =
	[
		.. IngestChannelConfiguration.Keys,
		.. AgentKeys
	];

	/// <summary>Reads the section into <paramref name="options"/>. A key that is absent leaves the option as it is.</summary>
	/// <param name="section">The section that holds the options.</param>
	/// <param name="options">The options to set.</param>
	/// <param name="allowOtherKeys"><c>true</c> when the section also holds the transport's settings, which their own reader checks.</param>
	/// <returns>The <c>DrainTimeout</c> of the section, or <c>null</c> when it has none.</returns>
	/// <exception cref="InvalidOperationException">The section has an unknown key, or a value that does not parse.</exception>
	public static TimeSpan? Read<TEvent>(IConfiguration section, ElasticAgentChannelOptions<TEvent> options, bool allowOtherKeys = false) where TEvent : class
	{
		_ = Guard.NotNull(section, nameof(section));
		_ = Guard.NotNull(options, nameof(options));
		var drain = IngestChannelConfiguration.ReadBufferOptions(section, options.BufferOptions, allowOtherKeys, AgentKeys);

		if (section[nameof(options.Path)] is { Length: > 0 } path)
			options.Path = path;
		if (section[nameof(options.Method)] is { Length: > 0 } method)
			options.Method = Method(section, method);
		if (IngestChannelConfiguration.Time(section, nameof(options.MaxRetryAfter)) is { } maxRetryAfter)
			options.MaxRetryAfter = maxRetryAfter;
		if (IngestChannelConfiguration.Time(section, nameof(options.WaitForCompletionTimeout)) is { } wait)
			options.WaitForCompletionTimeout = wait > TimeSpan.Zero ? wait : null;
		if (IngestChannelConfiguration.Bool(section, nameof(options.Compress)) is { } compress)
			options.Compress = compress;
		if (section[nameof(options.SecretHeader)] is { Length: > 0 } secretHeader)
			options.SecretHeader = secretHeader;
		if (section[nameof(options.SecretValue)] is { Length: > 0 } secretValue)
			options.SecretValue = secretValue;
		if (section[nameof(options.HmacHeader)] is { Length: > 0 } hmacHeader)
			options.HmacHeader = hmacHeader;
		if (section[nameof(options.HmacKey)] is { Length: > 0 } hmacKey)
			options.HmacKey = hmacKey;
		if (section[nameof(options.HmacAlgorithm)] is { Length: > 0 } algorithm)
			options.HmacAlgorithm = Algorithm(section, algorithm);
		if (section[nameof(options.HmacPrefix)] is { Length: > 0 } prefix)
			options.HmacPrefix = prefix;
		return drain;
	}

	private static Elastic.Transport.HttpMethod Method(IConfiguration section, string value) => value.ToUpperInvariant() switch
	{
		"POST" => Elastic.Transport.HttpMethod.POST,
		"PUT" => Elastic.Transport.HttpMethod.PUT,
		_ => throw Unsupported(section, value)
	};

	private static InvalidOperationException Unsupported(IConfiguration section, string value) =>
		new(
			$"The channel configuration at '{IngestChannelConfiguration.Path(section)}' has '{value}' for Method, which is not POST or PUT (the transport has no PATCH)."
		);

	private static HmacAlgorithm Algorithm(IConfiguration section, string value) =>
		string.Equals(value, "sha256", StringComparison.OrdinalIgnoreCase)
			? HmacAlgorithm.Sha256
			: string.Equals(value, "sha1", StringComparison.OrdinalIgnoreCase)
				? HmacAlgorithm.Sha1
				: throw new InvalidOperationException(
					$"The channel configuration at '{IngestChannelConfiguration.Path(section)}' has '{value}' for HmacAlgorithm, which is not Sha256 or Sha1."
				);
}
