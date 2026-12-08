// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping;

/// <summary>
/// Configures a scaled_float field: a floating point number stored as a long, scaled by <see cref="ScalingFactor"/>. Use it for decimal values with a known number of decimals; decimal properties are otherwise mapped as double.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ScaledFloatAttribute : Attribute
{
	/// <summary>The factor the value is multiplied by before it is stored as a long (default: 100, two decimals). Elasticsearch has no default, so it is always written.</summary>
	public double ScalingFactor { get; init; } = 100;

	/// <summary>Whether to store doc values for sorting/aggregations. Set to false to disable (default: true).</summary>
	public bool DocValues { get; init; } = true;

	/// <summary>Whether the field is searchable. Set to false to disable (default: true).</summary>
	public bool Index { get; init; } = true;
}
