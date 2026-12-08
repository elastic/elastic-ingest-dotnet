// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping;

/// <summary>
/// Configures a byte field. Elasticsearch's byte is signed (-128 to 127), so only sbyte properties are auto-inferred as byte; a .NET byte (0 to 255) maps to short.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ByteAttribute : Attribute
{
	/// <summary>Whether to store doc values for sorting/aggregations. Set to false to disable (default: true).</summary>
	public bool DocValues { get; init; } = true;

	/// <summary>Whether the field is searchable. Set to false to disable (default: true).</summary>
	public bool Index { get; init; } = true;
}
