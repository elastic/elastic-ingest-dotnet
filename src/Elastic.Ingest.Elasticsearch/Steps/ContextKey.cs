// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// A named slot of the <see cref="IngestContext"/>. A step declares the keys it needs (<see cref="IIngestStep.Requires"/>) and the keys it
/// fills in (<see cref="IIngestStep.Provides"/>), and a <see cref="StepPlan"/> checks that every key is filled in before a step needs it.
/// A key is identified by its instance: two keys with the same name are two slots.
/// </summary>
public abstract class ContextKey
{
	private protected ContextKey(string name) => Name = name;

	/// <summary>The name of the key, for messages.</summary>
	public string Name { get; }

	/// <inheritdoc />
	public override string ToString() => Name;
}

/// <summary>A <see cref="ContextKey"/> for a value of type <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class ContextKey<T> : ContextKey
{
	/// <summary>Creates a key.</summary>
	/// <param name="name">The name of the key, for messages.</param>
	public ContextKey(string name) : base(name)
	{ }
}
