// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Elastic.Channels.DiskSpooling;

/// <summary>
/// Reads <see cref="DiskSpoolOptions"/> from an <see cref="IConfiguration"/> section by hand, key by key, as <c>IngestChannelConfiguration</c> does for the
/// buffer options: no reflection, so it works trimmed and native AOT, and a key it does not know is an error, so a misspelled <c>MaxByte</c> does not pass.
/// </summary>
/// <remarks>
/// The keys are <c>Directory</c>, <c>SegmentMaxBytes</c>, <c>MaxBytes</c>, <c>MaxAge</c>, <c>FullMode</c> (<c>Wait</c>, <c>DropNewest</c>, <c>DropOldest</c>),
/// <c>Durability</c> (<c>OsBuffered</c>, <c>FsyncPerBatch</c>, <c>FsyncInterval</c>), <c>FsyncInterval</c>, <c>CheckpointInterval</c>, <c>CircuitThreshold</c>,
/// <c>CircuitBackoff</c>, <c>CircuitBackoffMax</c>, <c>DeadLetterOn</c> (names such as <c>Rejected, Exhausted</c>, or <c>None</c>), <c>DeadLetterMaxBytes</c>,
/// <c>BudgetGuarantee</c> and <c>BudgetWeight</c>. Times are time spans such as <c>00:00:05</c>. A key that is absent leaves the default. The budget itself, the
/// file system and the clock are objects, and are set in code.
/// </remarks>
public static class DiskSpoolConfiguration
{
	/// <summary>The keys of a section.</summary>
	public static IReadOnlyCollection<string> Keys { get; } =
	[
		nameof(DiskSpoolOptions.Directory),
		nameof(DiskSpoolOptions.SegmentMaxBytes),
		nameof(DiskSpoolOptions.MaxBytes),
		nameof(DiskSpoolOptions.MaxAge),
		nameof(DiskSpoolOptions.FullMode),
		nameof(DiskSpoolOptions.Durability),
		nameof(DiskSpoolOptions.FsyncInterval),
		nameof(DiskSpoolOptions.CheckpointInterval),
		nameof(DiskSpoolOptions.CircuitThreshold),
		nameof(DiskSpoolOptions.CircuitBackoff),
		nameof(DiskSpoolOptions.CircuitBackoffMax),
		nameof(DiskSpoolOptions.DeadLetterOn),
		nameof(DiskSpoolOptions.DeadLetterMaxBytes),
		nameof(DiskSpoolOptions.BudgetGuarantee),
		nameof(DiskSpoolOptions.BudgetWeight)
	];

	/// <summary>Reads the options of a spool from a section. A key that is absent leaves the option as it is in <paramref name="options"/>.</summary>
	/// <param name="section">The section that holds the keys.</param>
	/// <param name="options">The options to set, or <c>null</c> for new ones.</param>
	/// <exception cref="InvalidOperationException">The section has an unknown key, or a value that does not parse.</exception>
	public static DiskSpoolOptions Read(IConfiguration section, DiskSpoolOptions? options = null)
	{
#pragma warning disable CA1510 // ArgumentNullException.ThrowIfNull does not exist on the netstandard targets
		if (section is null)
			throw new ArgumentNullException(nameof(section));
#pragma warning restore CA1510
		var unknown = section.GetChildren().Select(c => c.Key).Where(k => !Keys.Contains(k, StringComparer.OrdinalIgnoreCase)).ToArray();
		if (unknown.Length > 0)
			throw new InvalidOperationException(
				$"The disk spool configuration at '{Path(section)}' has keys that the spool does not know: {string.Join(", ", unknown)}. The keys are: {string.Join(", ", Keys)}."
			);

		options ??= new DiskSpoolOptions();
		if (section[nameof(DiskSpoolOptions.Directory)] is { Length: > 0 } directory)
			options.Directory = directory;
		if (Long(section, nameof(DiskSpoolOptions.SegmentMaxBytes)) is { } segment)
			options.SegmentMaxBytes = segment;
		if (Long(section, nameof(DiskSpoolOptions.MaxBytes)) is { } max)
			options.MaxBytes = max;
		if (Time(section, nameof(DiskSpoolOptions.MaxAge)) is { } age)
			options.MaxAge = age;
		if (Name(section, nameof(DiskSpoolOptions.FullMode), FullModes) is { } mode)
			options.FullMode = mode;
		if (Name(section, nameof(DiskSpoolOptions.Durability), Durabilities) is { } durability)
			options.Durability = durability;
		if (Time(section, nameof(DiskSpoolOptions.FsyncInterval)) is { } fsync)
			options.FsyncInterval = fsync;
		if (Time(section, nameof(DiskSpoolOptions.CheckpointInterval)) is { } checkpoint)
			options.CheckpointInterval = checkpoint;
		if (Long(section, nameof(DiskSpoolOptions.CircuitThreshold)) is { } threshold)
			options.CircuitThreshold = checked((int)threshold);
		if (Time(section, nameof(DiskSpoolOptions.CircuitBackoff)) is { } backoff)
			options.CircuitBackoff = backoff;
		if (Time(section, nameof(DiskSpoolOptions.CircuitBackoffMax)) is { } backoffMax)
			options.CircuitBackoffMax = backoffMax;
		if (Reasons(section, nameof(DiskSpoolOptions.DeadLetterOn)) is { } reasons)
			options.DeadLetterOn = reasons;
		if (Long(section, nameof(DiskSpoolOptions.DeadLetterMaxBytes)) is { } letters)
			options.DeadLetterMaxBytes = letters;
		if (Long(section, nameof(DiskSpoolOptions.BudgetGuarantee)) is { } guarantee)
			options.BudgetGuarantee = guarantee;
		if (Long(section, nameof(DiskSpoolOptions.BudgetWeight)) is { } weight)
			options.BudgetWeight = checked((int)weight);
		return options;
	}

	private static readonly char[] Comma =
	[
		','
	];

	private static readonly (string Name, SpoolFullMode Value)[] FullModes =
	[
		(nameof(SpoolFullMode.Wait), SpoolFullMode.Wait),
		(nameof(SpoolFullMode.DropNewest), SpoolFullMode.DropNewest),
		(nameof(SpoolFullMode.DropOldest), SpoolFullMode.DropOldest)
	];

	private static readonly (string Name, SpoolDurability Value)[] Durabilities =
	[
		(nameof(SpoolDurability.OsBuffered), SpoolDurability.OsBuffered),
		(nameof(SpoolDurability.FsyncPerBatch), SpoolDurability.FsyncPerBatch),
		(nameof(SpoolDurability.FsyncInterval), SpoolDurability.FsyncInterval)
	];

	private static readonly (string Name, DeadLetterReason Value)[] ReasonNames =
	[
		(nameof(DeadLetterReason.None), DeadLetterReason.None),
		(nameof(DeadLetterReason.Rejected), DeadLetterReason.Rejected),
		(nameof(DeadLetterReason.Exhausted), DeadLetterReason.Exhausted),
		(nameof(DeadLetterReason.Evicted), DeadLetterReason.Evicted),
		(nameof(DeadLetterReason.Expired), DeadLetterReason.Expired)
	];

	private static string Path(IConfiguration section) => section is IConfigurationSection s ? s.Path : "(root)";

	private static Exception Bad(IConfiguration section, string key, string value, string expected) =>
		new InvalidOperationException($"The disk spool configuration at '{Path(section)}' has '{value}' for {key}, which is not {expected}.");

	private static long? Long(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				? number
				: throw Bad(section, key, value, "a whole number")
			: null;

	private static TimeSpan? Time(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time) ? time : throw Bad(section, key, value, "a time span such as 00:00:05")
			: null;

	// matched by name, not through Enum.Parse, which needs reflection over the enum
	private static T? Name<T>(IConfiguration section, string key, (string Name, T Value)[] names) where T : struct
	{
		if (section[key] is not { Length: > 0 } value)
			return null;
		foreach (var (name, result) in names)
			if (string.Equals(name, value.Trim(), StringComparison.OrdinalIgnoreCase))
				return result;
		throw Bad(section, key, value, "one of " + string.Join(", ", names.Select(n => n.Name)));
	}

	private static DeadLetterReason? Reasons(IConfiguration section, string key)
	{
		if (section[key] is not { Length: > 0 } value)
			return null;
		var reasons = DeadLetterReason.None;
		foreach (var part in value.Split(Comma, StringSplitOptions.RemoveEmptyEntries))
		{
			var found = false;
			foreach (var (name, reason) in ReasonNames)
			{
				if (!string.Equals(name, part.Trim(), StringComparison.OrdinalIgnoreCase))
					continue;
				reasons |= reason;
				found = true;
				break;
			}
			if (!found)
				throw Bad(section, key, value, "a list of " + string.Join(", ", ReasonNames.Select(n => n.Name)));
		}
		return reasons;
	}
}
