// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

namespace Elastic.Mapping;

/// <summary>
/// Configures a date_nanos field: a date with nanosecond precision (a date field has milliseconds).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class DateNanosAttribute : Attribute
{
	/// <summary>The date format(s), for example <c>strict_date_optional_time_nanos</c>. Leave null for the Elasticsearch default.</summary>
	public string? Format { get; init; }

	/// <summary>Whether to store doc values for sorting/aggregations. Set to false to disable (default: true).</summary>
	public bool DocValues { get; init; } = true;

	/// <summary>Whether the field is searchable. Set to false to disable (default: true).</summary>
	public bool Index { get; init; } = true;
}
