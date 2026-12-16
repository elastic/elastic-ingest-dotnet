// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Channels;
using Elastic.Channels;
using Microsoft.Extensions.Configuration;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>
/// Reads the options of a channel and its buffer from an <see cref="IConfiguration"/> section by hand, key by key, in the style of the transport's reader in
/// <c>Elastic.Transport.Extensions.DependencyInjection</c>. The binder of <c>Microsoft.Extensions.Configuration</c> uses reflection, which a trimmed or native AOT
/// application cannot rely on, and it ignores a key it does not know, so a misspelled <c>ExportMaxRetrys</c> would pass without a word. Here an unknown key is an
/// error and a value that does not parse names its key.
/// </summary>
/// <remarks>
/// <para>
/// A section that holds the channel options next to the transport settings is read by both. Pass <see cref="Keys"/> as the additional keys of
/// <c>ToTransportConfiguration</c> so the transport accepts them, and pass <c>allowOtherKeys: true</c> here so this reader leaves the transport's keys to it. The
/// two readers then reject exactly the keys that neither of them knows.
/// </para>
/// <para>
/// The keys are <c>InboundBufferMaxSize</c>, <c>OutboundBufferMaxSize</c>, <c>OutboundBufferMaxBytes</c> (not on <c>netstandard2.0</c>),
/// <c>OutboundBufferMaxLifetime</c>, <c>ExportMaxConcurrency</c>, <c>ExportGuaranteedSlots</c>, <c>ExportMaxRetries</c>, <c>BoundedChannelFullMode</c>,
/// <c>DrainTimeout</c>, <c>DisableLogging</c> and <c>Spool</c>, a section that this reader does not read: <c>DiskSpoolConfiguration.Read</c> in <c>Elastic.Channels.DiskSpooling</c> does. Times are time spans such as <c>00:00:05</c>. A key that is absent leaves the default.
/// </para>
/// </remarks>
public static class IngestChannelConfiguration
{
	private const string DrainTimeoutKey = "DrainTimeout";
	private const string DisableLoggingKey = "DisableLogging";
	private const string SpoolKey = "Spool";

	private static readonly string[] BufferKeys =
	[
		nameof(BufferOptions.InboundBufferMaxSize),
		nameof(BufferOptions.OutboundBufferMaxSize),
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
		nameof(BufferOptions.OutboundBufferMaxBytes),
#endif
		nameof(BufferOptions.OutboundBufferMaxLifetime),
		nameof(BufferOptions.ExportMaxConcurrency),
		nameof(BufferOptions.ExportGuaranteedSlots),
		nameof(BufferOptions.ExportMaxRetries),
		nameof(BufferOptions.BoundedChannelFullMode)
	];

	/// <summary>The keys of the channel options a section may hold: the buffer options, <c>DrainTimeout</c>, <c>DisableLogging</c> and the <c>Spool</c> section.</summary>
	public static IReadOnlyCollection<string> Keys { get; } =
	[
		.. BufferKeys,
		DrainTimeoutKey,
		DisableLoggingKey,
		SpoolKey
	];

	/// <summary>Reads the buffer options from a section and sets them on <paramref name="options"/>. A key that is absent leaves the option as it is.</summary>
	/// <param name="section">The section that holds the channel options.</param>
	/// <param name="options">The buffer options to set.</param>
	/// <param name="allowOtherKeys"><c>true</c> when the section also holds keys of the transport, which its own reader checks. <c>false</c> rejects any key that is not in <see cref="Keys"/>.</param>
	/// <returns>The <c>DrainTimeout</c> of the section, or <c>null</c> when it has none.</returns>
	/// <exception cref="InvalidOperationException">The section has an unknown key, or a value that does not parse.</exception>
	public static TimeSpan? ReadBufferOptions(IConfiguration section, BufferOptions options, bool allowOtherKeys = false) =>
		ReadBufferOptions(section, options, allowOtherKeys, null);

	internal static TimeSpan? ReadBufferOptions(IConfiguration section, BufferOptions options, bool allowOtherKeys, IEnumerable<string>? moreKeys)
	{
		_ = Guard.NotNull(section, nameof(section));
		_ = Guard.NotNull(options, nameof(options));
		var settings = Parse(section, allowOtherKeys, moreKeys);
		settings.ApplyTo(options);
		return settings.DrainTimeout;
	}

	internal static Settings Parse(IConfiguration section, bool allowOtherKeys, IEnumerable<string>? moreKeys = null)
	{
		if (!allowOtherKeys)
		{
			var more = moreKeys?.ToArray() ?? [];
			var unknown = section
				.GetChildren()
				.Select(c => c.Key)
				.Where(k => !Keys.Contains(k, StringComparer.OrdinalIgnoreCase) && !more.Contains(k, StringComparer.OrdinalIgnoreCase))
				.ToArray();
			if (unknown.Length > 0)
			{
				throw new InvalidOperationException(
					$"The channel configuration at '{Path(section)}' has keys that the channel does not know: {string.Join(", ", unknown)}. The keys are: {string.Join(", ", Keys.Concat(more))}."
				);
			}
		}

		return new Settings
		{
			InboundBufferMaxSize = Int(section, nameof(BufferOptions.InboundBufferMaxSize)),
			OutboundBufferMaxSize = Int(section, nameof(BufferOptions.OutboundBufferMaxSize)),
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
			OutboundBufferMaxBytes = Long(section, nameof(BufferOptions.OutboundBufferMaxBytes)),
#endif
			OutboundBufferMaxLifetime = Time(section, nameof(BufferOptions.OutboundBufferMaxLifetime)),
			ExportMaxConcurrency = Int(section, nameof(BufferOptions.ExportMaxConcurrency)),
			ExportGuaranteedSlots = Int(section, nameof(BufferOptions.ExportGuaranteedSlots)),
			ExportMaxRetries = Int(section, nameof(BufferOptions.ExportMaxRetries)),
			BoundedChannelFullMode = FullMode(section, nameof(BufferOptions.BoundedChannelFullMode)),
			DrainTimeout = Time(section, DrainTimeoutKey),
			DisableLogging = Bool(section, DisableLoggingKey)
		};
	}

	internal sealed class Settings
	{
		public int? InboundBufferMaxSize { get; set; }
		public int? OutboundBufferMaxSize { get; set; }
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
		public long? OutboundBufferMaxBytes { get; set; }
#endif
		public TimeSpan? OutboundBufferMaxLifetime { get; set; }
		public int? ExportMaxConcurrency { get; set; }
		public int? ExportGuaranteedSlots { get; set; }
		public int? ExportMaxRetries { get; set; }
		public BoundedChannelFullMode? BoundedChannelFullMode { get; set; }
		public TimeSpan? DrainTimeout { get; set; }
		public bool? DisableLogging { get; set; }

		public void ApplyTo(BufferOptions options)
		{
			if (InboundBufferMaxSize is { } inbound)
				options.InboundBufferMaxSize = inbound;
			if (OutboundBufferMaxSize is { } outbound)
				options.OutboundBufferMaxSize = outbound;
#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
			if (OutboundBufferMaxBytes is { } bytes)
				options.OutboundBufferMaxBytes = bytes;
#endif
			if (OutboundBufferMaxLifetime is { } lifetime)
				options.OutboundBufferMaxLifetime = lifetime;
			if (ExportMaxConcurrency is { } concurrency)
				options.ExportMaxConcurrency = concurrency;
			if (ExportGuaranteedSlots is { } slots)
				options.ExportGuaranteedSlots = slots;
			if (ExportMaxRetries is { } retries)
				options.ExportMaxRetries = retries;
			if (BoundedChannelFullMode is { } mode)
				options.BoundedChannelFullMode = mode;
		}
	}

	internal static string Path(IConfiguration section) => section is IConfigurationSection s ? s.Path : "(root)";

	internal static TimeSpan? Time(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time)
				? time
				: throw new InvalidOperationException(
					$"The channel configuration at '{Path(section)}' has '{value}' for {key}, which is not a time span such as 00:00:05."
				)
			: null;

	private static int? Int(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				? number
				: throw new InvalidOperationException($"The channel configuration at '{Path(section)}' has '{value}' for {key}, which is not a whole number.")
			: null;

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
	private static long? Long(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				? number
				: throw new InvalidOperationException($"The channel configuration at '{Path(section)}' has '{value}' for {key}, which is not a whole number.")
			: null;
#endif

	internal static bool? Bool(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? bool.TryParse(value, out var flag)
				? flag
				: throw new InvalidOperationException($"The channel configuration at '{Path(section)}' has '{value}' for {key}, which is not true or false.")
			: null;

	private static readonly (string Name, BoundedChannelFullMode Mode)[] FullModes =
	[
		(nameof(BoundedChannelFullMode.Wait), BoundedChannelFullMode.Wait),
		(nameof(BoundedChannelFullMode.DropNewest), BoundedChannelFullMode.DropNewest),
		(nameof(BoundedChannelFullMode.DropOldest), BoundedChannelFullMode.DropOldest),
		(nameof(BoundedChannelFullMode.DropWrite), BoundedChannelFullMode.DropWrite)
	];

	// matched by name, not through Enum.Parse, which needs reflection over the enum
	private static BoundedChannelFullMode? FullMode(IConfiguration section, string key)
	{
		if (section[key] is not { Length: > 0 } value)
			return null;
		foreach (var (name, mode) in FullModes)
		{
			if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
				return mode;
		}

		throw new InvalidOperationException(
			$"The channel configuration at '{Path(section)}' has '{value}' for {key}, which is not one of {string.Join(", ", FullModes.Select(m => m.Name))}."
		);
	}
}
