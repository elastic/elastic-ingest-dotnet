// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// What the steps of a plan share: the transport, how failures are reported, the clock, and the values steps hand to the steps after them,
/// each under a <see cref="ContextKey{T}"/>. A step reads only what it declared in <see cref="IIngestStep.Requires"/>.
/// </summary>
public sealed class IngestContext
{
	private readonly Dictionary<ContextKey, object?> _values = [];

	/// <summary>Creates a context.</summary>
	/// <param name="transport">The transport to the cluster.</param>
	/// <param name="bootstrapMethod">How a failure of a step is reported.</param>
	/// <param name="timeProvider">The clock steps wait on. The system clock when not given.</param>
	public IngestContext(ITransport transport, BootstrapMethod bootstrapMethod = BootstrapMethod.Failure, TimeProvider? timeProvider = null)
	{
		Transport = transport ?? throw new ArgumentNullException(nameof(transport));
		BootstrapMethod = bootstrapMethod;
		TimeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <summary>The transport to the cluster.</summary>
	public ITransport Transport { get; }

	/// <summary>How a failure of a step is reported.</summary>
	public BootstrapMethod BootstrapMethod { get; }

	/// <summary>The clock steps wait on.</summary>
	public TimeProvider TimeProvider { get; }

	/// <summary>Whether a value is set under the key.</summary>
	public bool Has(ContextKey key) => _values.ContainsKey(key ?? throw new ArgumentNullException(nameof(key)));

	/// <summary>Sets the value of a key. A key is set once: a second value is a defect of a step, not an update.</summary>
	public void Set<T>(ContextKey<T> key, T value)
	{
		_ = key ?? throw new ArgumentNullException(nameof(key));
		if (_values.ContainsKey(key))
			throw new InvalidOperationException($"The context key '{key.Name}' is already set.");
		_values.Add(key, value);
	}

	/// <summary>Gets the value of a key, which a step that requires it can rely on being set.</summary>
	/// <exception cref="InvalidOperationException">No step set the key.</exception>
	public T Get<T>(ContextKey<T> key) =>
		TryGet(key, out var value)
			? value
			: throw new InvalidOperationException($"The context key '{key?.Name}' is not set: no step before this one provided it.");

	/// <summary>Gets the value of a key when it is set.</summary>
	public bool TryGet<T>(ContextKey<T> key, out T value)
	{
		_ = key ?? throw new ArgumentNullException(nameof(key));
		if (_values.TryGetValue(key, out var boxed))
		{
			value = (T)boxed!;
			return true;
		}
		value = default!;
		return false;
	}
}
