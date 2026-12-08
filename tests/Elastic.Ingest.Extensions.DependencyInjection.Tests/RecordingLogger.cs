// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>One call to <see cref="ILogger.Log{TState}"/>: what a test asserts on, down to the event id and the structured fields.</summary>
public sealed record LogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception, IReadOnlyDictionary<string, object?> Fields)
{
	public T Field<T>(string name) => (T)Fields[name]!;
}

/// <summary>An <see cref="ILogger"/> that records every entry, thread safe, and can be made to throw.</summary>
public sealed class RecordingLogger(LogLevel minimum = LogLevel.Trace, bool throws = false) : ILogger
{
	private readonly ConcurrentQueue<LogEntry> _entries = new();

	public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

	public IReadOnlyList<LogEntry> Of(EventId id) => _entries.Where(e => e.EventId == id).ToList();

	public IReadOnlyList<LogEntry> Errors => _entries.Where(e => e.Level >= LogLevel.Error).ToList();

	public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

	public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		if (throws)
			throw new InvalidOperationException("the logger is broken");
		var fields = new Dictionary<string, object?>();
		if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
			foreach (var (key, value) in pairs)
				fields[key] = value;
		_entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), exception, fields));
	}
}

/// <summary>An <see cref="ILoggerFactory"/> that hands out one <see cref="RecordingLogger"/> and remembers the category it was asked for.</summary>
public sealed class RecordingFactory : ILoggerFactory
{
	public RecordingLogger Logger { get; } = new();

	public string? LastCategory { get; private set; }

	public ILogger CreateLogger(string categoryName)
	{
		LastCategory = categoryName;
		return Logger;
	}

	public void AddProvider(ILoggerProvider provider) { }

	public void Dispose() { }
}
