// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Globalization;

namespace Elastic.Ingest.Elasticsearch.Serialization;

/// <summary>
/// <c>string.Format(InvariantCulture, format, time)</c> for the index name of every document. A format with one <c>{0:spec}</c> placeholder
/// whose spec only has the date parts <c>y</c>, <c>M</c> and <c>d</c> and plain separators, such as <c>{0:yyyy.MM.dd}</c>, gives the same
/// name for every document of a day, so the name is kept and a document of that day allocates nothing. Any other format goes to
/// <c>string.Format</c>, so the result, and the exception of an invalid format, are those of <c>string.Format</c>.
/// </summary>
internal static class IndexNameFormat
{
	// the format most recently used: a channel formats every document with the same one
	private static Parsed? _last;

	public static string Format(string format, DateTimeOffset time)
	{
		var parsed = _last;
		if (parsed is null || !ReferenceEquals(parsed.Format, format) && !string.Equals(parsed.Format, format, StringComparison.Ordinal))
			_last = parsed = Parse(format);

		if (!parsed.IsDayGranular)
			return string.Format(CultureInfo.InvariantCulture, format, time);

		// DateTimeOffset.Ticks is the local clock: the date parts of the spec only depend on the local day
		var day = time.Ticks / TimeSpan.TicksPerDay;
		var last = parsed.LastName;
		if (last is not null && last.Day == day)
			return last.Name;

		var name = string.Format(CultureInfo.InvariantCulture, format, time);
		parsed.LastName = new DayName(day, name);
		return name;
	}

	private static Parsed Parse(string format)
	{
		var open = format.IndexOf('{');
		var close = format.IndexOf('}');
		// exactly one placeholder with a spec: no escaped or second brace anywhere else
		if (open < 0 || close < open || format.IndexOf('{', open + 1) >= 0 || format.IndexOf('}', close + 1) >= 0)
			return new Parsed(format, false);

		var inner = format.Substring(open + 1, close - open - 1);
		if (inner.Length <= 2 || inner[0] != '0' || inner[1] != ':')
			return new Parsed(format, false);

		foreach (var c in inner.Substring(2))
		{
			if (c is not ('y' or 'M' or 'd' or '.' or '-' or '_' or ' '))
				return new Parsed(format, false);
		}

		return new Parsed(format, true);
	}

	private sealed class DayName(long day, string name)
	{
		public long Day { get; } = day;
		public string Name { get; } = name;
	}

	private sealed class Parsed(string format, bool isDayGranular)
	{
		public string Format { get; } = format;
		public bool IsDayGranular { get; } = isDayGranular;

		// replaced as a whole, so a reader sees a day with its own name
		public volatile DayName? LastName;
	}
}
