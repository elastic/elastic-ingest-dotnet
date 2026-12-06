// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;

namespace Elastic.Channels.Tests;

/// <summary>
/// Listens to the <c>Elastic.Channels</c> meter and keeps what one channel measured, told apart from the channels of other tests by its
/// <c>channel</c> tag. Counters and histograms add up; an observable instrument keeps its last observation, taken with <see cref="Observe"/>.
/// </summary>
public sealed class MetricsRecorder : IDisposable
{
	public sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

	private readonly MeterListener _listener = new();
	private readonly ConcurrentQueue<Measurement> _measurements = new();
	private readonly ConcurrentDictionary<string, double> _observed = new();

	public MetricsRecorder(string channel)
	{
		Channel = channel;
		_listener.InstrumentPublished = (instrument, listener) =>
		{
			if (instrument.Meter.Name == "Elastic.Channels")
				listener.EnableMeasurementEvents(instrument);
		};
		_listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
		_listener.SetMeasurementEventCallback<int>((i, v, t, _) => Record(i, v, t));
		_listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
		_listener.Start();
	}

	/// <summary>The value of the <c>channel</c> tag this recorder keeps.</summary>
	public string Channel { get; }

	private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
	{
		var dictionary = new Dictionary<string, object?>();
		foreach (var tag in tags)
			dictionary[tag.Key] = tag.Value;
		if (!dictionary.TryGetValue("channel", out var channel) || !Equals(channel, Channel))
			return;
		if (instrument.IsObservable)
			_observed[instrument.Name] = value;
		else
			_measurements.Enqueue(new Measurement(instrument.Name, value, dictionary));
	}

	/// <summary>Every measurement of a counter or histogram, in the order they came.</summary>
	public Measurement[] All => _measurements.ToArray();

	/// <summary>The sum of a counter or histogram, over the measurements whose tags include all of <paramref name="tags"/>.</summary>
	public double Sum(string instrument, params (string Key, object Value)[] tags) =>
		_measurements.Where(m => m.Instrument == instrument && tags.All(t => m.Tags.TryGetValue(t.Key, out var v) && Equals(v, t.Value))).Sum(m => m.Value);

	/// <summary>The number of measurements of an instrument.</summary>
	public int Count(string instrument) => _measurements.Count(m => m.Instrument == instrument);

	/// <summary>Reads an observable instrument now, as a collector would.</summary>
	public double Observe(string instrument)
	{
		_listener.RecordObservableInstruments();
		return _observed.TryGetValue(instrument, out var value) ? value : double.NaN;
	}

	public void Dispose() => _listener.Dispose();
}
