// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Elastic.Channels.Diagnostics;

/// <summary>
/// The metrics of one channel, see "Metrics" in docs/architecture/channel-lifecycle.md. It owns a <see cref="Meter"/> and keeps no state
/// of its own: the counters add up at the places where the channel already marks the end of an item, and the two gauges read counters
/// the channel keeps for its lifecycle.
/// </summary>
internal sealed class ChannelMetrics : IDisposable
{
	public const string MeterName = "Elastic.Channels";

	public const string EndExported = "exported";
	public const string EndExhausted = "exhausted";
	public const string EndDropped = "dropped";
	public const string EndAbandoned = "abandoned";

	private readonly Meter _meter = new(MeterName, typeof(ChannelMetrics).Assembly.GetName().Version?.ToString());
	private readonly TagList _tags;

	private readonly Counter<long> _published;
	private readonly Counter<long> _publishFailed;
	private readonly Counter<long> _ended;
	private readonly Counter<long> _retried;
	private readonly Counter<long> _exports;
	private readonly Counter<long> _blocked;
	private readonly Histogram<long> _exportItems;
	private readonly Histogram<double> _exportDuration;
	private readonly Histogram<double> _bufferDuration;

	public ChannelMetrics(string channelName, IEnumerable<KeyValuePair<string, object?>> tags, Func<long> pending, Func<int> exportsInflight)
	{
		_tags = new TagList
		{
			{
				"channel",
				channelName
			}
		};
		foreach (var tag in tags)
			_tags.Add(tag);

		_published = _meter.CreateCounter<long>("elastic.channels.items.published", "{item}", "Items accepted into the inbound channel");
		_publishFailed = _meter.CreateCounter<long>("elastic.channels.items.publish.failed", "{item}", "Writes that were not accepted");
		_ended = _meter.CreateCounter<long>("elastic.channels.items.ended", "{item}", "Items that reached an end: exported, exhausted, dropped or abandoned");
		_retried = _meter.CreateCounter<long>("elastic.channels.items.retried", "{item}", "Items sent again after a retryable result");
		_exports = _meter.CreateCounter<long>("elastic.channels.exports", "{export}", "Calls of the export");
		_blocked = _meter.CreateCounter<long>("elastic.channels.writes.blocked", "{write}", "Writes that had to wait for room in the inbound channel");
		_exportItems = _meter.CreateHistogram<long>("elastic.channels.export.items", "{item}", "Items in each call of the export");
		_exportDuration = _meter.CreateHistogram<double>("elastic.channels.export.duration", "s", "Duration of each call of the export");
		_bufferDuration = _meter.CreateHistogram<double>(
			"elastic.channels.buffer.duration",
			"s",
			"How long a buffer waited between its first write and its flush"
		);

		_ = _meter.CreateObservableUpDownCounter(
			"elastic.channels.items.pending",
			() => new Measurement<long>(pending(), _tags),
			"{item}",
			"Items accepted that have not reached an end"
		);
		_ = _meter.CreateObservableUpDownCounter(
			"elastic.channels.exports.inflight",
			() => new Measurement<int>(exportsInflight(), _tags),
			"{export}",
			"Exports running"
		);
	}

	public void Published() => _published.Add(1, _tags);

	public void PublishFailed() => _publishFailed.Add(1, _tags);

	public void WriteBlocked() => _blocked.Add(1, _tags);

	public void Retried(int items) => _retried.Add(items, _tags);

	public void BufferWaited(TimeSpan waited) => _bufferDuration.Record(waited.TotalSeconds, _tags);

	/// <summary>One call of the export has returned, or thrown.</summary>
	public void Exported(int items, bool threw, TimeSpan took)
	{
		var tags = _tags;
		tags.Add("outcome", threw ? "exception" : "response");
		_exports.Add(1, tags);
		_exportItems.Record(items, _tags);
		_exportDuration.Record(took.TotalSeconds, _tags);
	}

	/// <summary>The items of one buffer reached an end. Recorded before they stop being pending, so whoever the drain wakes reads it.</summary>
	public void Ended(int exported, int exhausted, int abandoned)
	{
		End(EndExported, exported);
		End(EndExhausted, exhausted);
		End(EndAbandoned, abandoned);
	}

	public void Dropped() => End(EndDropped, 1);

	private void End(string end, int items)
	{
		if (items <= 0)
			return;
		var tags = _tags;
		tags.Add("end", end);
		_ended.Add(items, tags);
	}

	public void Dispose() => _meter.Dispose();
}
