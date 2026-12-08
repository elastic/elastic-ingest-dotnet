// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using Elastic.Mapping;

namespace Performance.Common;

/// <summary>The type contexts the benchmarks write with: the channel needs one to know where a document goes.</summary>
public static class BenchContext
{
	public static ElasticsearchTypeContext Index<T>(string writeTarget) => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = writeTarget },
		new SearchStrategy(),
		EntityTarget.Index)
	{
		MappedType = typeof(T),
	};

	public static ElasticsearchTypeContext DataStream<T>(string type = "logs", string dataset = "generic", string @namespace = "default") => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { Type = type, Dataset = dataset, Namespace = @namespace },
		new SearchStrategy(),
		EntityTarget.DataStream)
	{
		MappedType = typeof(T),
	};
}
