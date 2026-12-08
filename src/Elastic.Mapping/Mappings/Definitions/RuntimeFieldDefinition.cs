// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Mapping.Mappings.Definitions;

/// <summary>A runtime field definition.</summary>
/// <param name="RuntimeType">The runtime field type: <c>boolean</c>, <c>composite</c>, <c>date</c>, <c>double</c>, <c>geo_point</c>, <c>ip</c>, <c>keyword</c>, <c>long</c> or <c>lookup</c>.</param>
/// <param name="Script">The Painless script that emits the value at query time.</param>
public sealed record RuntimeFieldDefinition(string RuntimeType, string Script)
{
	/// <summary>Converts the definition to a JSON object for Elasticsearch.</summary>
	public JsonObject ToJson() =>
		new()
		{
			["type"] = RuntimeType,
			["script"] = new JsonObject
			{
				["source"] = Script
			}
		};
}
