// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping;

/// <summary>
/// Configures a binary field: a Base64 encoded string. byte[], Memory&lt;byte&gt; and ReadOnlyMemory&lt;byte&gt;
/// properties are auto-inferred, so this is only needed to customize options. A binary field is not searchable.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class BinaryAttribute : Attribute
{
	/// <summary>Whether to store doc values. Set to true to enable (default: false, unlike other types).</summary>
	public bool DocValues { get; init; }

	/// <summary>Whether to store the field outside of _source. Set to true to enable (default: false).</summary>
	public bool Store { get; init; }
}
