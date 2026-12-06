// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Ingest.Elasticsearch.Serialization;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;

/// <summary>The index name of every document is <c>string.Format(InvariantCulture, format, time)</c>, whatever way it is computed.</summary>
public class IndexNameFormatTests
{
	private static readonly string[] Placeholders =
	[
		"{0}", "{0:yyyy.MM.dd}", "{0:yyyy.MM.dd.HHmmss}", "{0:yyyy-MM}", "{0:yyyy_MM_dd}", "{0:dddd MMMM}", "{0:d}", "{0:M}", "{0:y}", "{0:yyyy.MM.dd HH}", "{0:yyyy.MM.dd'T'}", "{0:o}", "{0:s}", "{0:HH}", "{0:yyyy.MM.dd zzz}", "{0:yyyy'x'MM}",
		// not simple: alignment, an empty spec, a second argument or placeholder, an escaped brace, a spec of a placeholder that is not there
		"{0,30}", "{0:}", "{1}", "{0}{0}", "{0:yyyy}-{0:MM}", "{{", "}}", "{{0}}", "{0:yyyy}}", "{0", "0}", "{", "}", "{0:{}", "{0:q}"
	];

	private static readonly string[] Texts = ["", "docs-", "-latest", "my index", "é日本", "a{{b", "x}}y", "{{", "0"];

	private static readonly Gen<string> Formats =
		Gen.Select(Gen.OneOf(Texts), Gen.OneOf(Placeholders), Gen.OneOf(Texts), (a, p, b) => a + p + b);

	private static readonly Gen<DateTimeOffset> Times =
		Gen.Select(Gen.Long[DateTimeOffset.MinValue.UtcTicks + TimeSpan.TicksPerDay * 2, DateTimeOffset.MaxValue.UtcTicks - TimeSpan.TicksPerDay * 2],
			Gen.Int[-14 * 60, 14 * 60], (ticks, minutes) => new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(minutes)));

	private static string Expected(string format, DateTimeOffset time, out string? exception)
	{
		try
		{
			exception = null;
			return string.Format(CultureInfo.InvariantCulture, format, time);
		}
		catch (Exception e)
		{
			exception = e.GetType().Name;
			return "";
		}
	}

	[Test]
	public async Task FormatsLikeStringFormatOrFailsLikeIt()
	{
		// a document of the same day, one a little later that may be of the next day, and the first time again: a name kept for a day must
		// only be used for that day
		await Gen.Select(Formats, Times, Gen.Int[-3 * 24 * 60, 3 * 24 * 60]).SampleAsync(x =>
		{
			var (format, time, minutes) = x;
			var other = time.UtcTicks + TimeSpan.FromMinutes(minutes).Ticks is > 0 and var ticks && ticks < DateTimeOffset.MaxValue.UtcTicks
				? time.AddMinutes(minutes)
				: time;
			foreach (var at in new[] { time, other, time, other })
			{
				var expected = Expected(format, at, out var expectedException);
				var actual = "";
				string? actualException = null;
				try { actual = IndexNameFormat.Format(format, at); }
				catch (Exception e) { actualException = e.GetType().Name; }

				actualException.Should().Be(expectedException, $"format {format} at {at:o}");
				actual.Should().Be(expected, $"format {format} at {at:o}");
			}

			return Task.CompletedTask;
		}, iter: 4000);
	}

	[Test]
	public void AlternatingFormatsDoNotLeakIntoEachOther()
	{
		var time = new DateTimeOffset(2026, 12, 6, 18, 30, 15, TimeSpan.FromHours(1));
		for (var i = 0; i < 4; i++)
		{
			IndexNameFormat.Format("a-{0:yyyy.MM.dd}", time).Should().Be("a-2026.12.06");
			IndexNameFormat.Format("b-{0:yyyy.MM}", time).Should().Be("b-2026.12");
			IndexNameFormat.Format("c-{{0}}-{0:yyyy}", time).Should().Be("c-{0}-2026");
		}
	}

	/// <summary>
	/// The reason the type exists: the name of a day is not formatted again for every document. A regression to formatting each time makes this
	/// fail, as CsCheck measures the two with a statistical test rather than a fixed ratio, and checks they give the same names.
	/// </summary>
	[Test]
	public void ANameKeptForTheDayIsFasterThanFormattingEveryDocument()
	{
		const string format = "logs-{0:yyyy.MM.dd}";
		var start = new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
		// a day of documents, a few thousand per minute
		var times = Enumerable.Range(0, 1440).Select(m => start.AddMinutes(m)).ToArray();
		Check.Faster(
			() => { var last = ""; foreach (var t in times) last = IndexNameFormat.Format(format, t); return last; },
			() => { var last = ""; foreach (var t in times) last = string.Format(CultureInfo.InvariantCulture, format, t); return last; },
			(a, b) => a == b,
			timeout: 120,
			writeLine: Console.WriteLine
		);
	}
}
