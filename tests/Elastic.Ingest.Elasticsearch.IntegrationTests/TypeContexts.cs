// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Mapping;

namespace Elastic.Ingest.Elasticsearch.IntegrationTests;

/// <summary>The type contexts the tests write with: a channel writes where its context says.</summary>
public static class TypeContexts
{
	/// <summary>A fixed index <paramref name="writeTarget"/>, with the document id taken from the document when <paramref name="id"/> is given.</summary>
	public static ElasticsearchTypeContext Index<T>(string writeTarget, Func<T, string>? id = null) where T : class => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = writeTarget },
		new SearchStrategy(),
		EntityTarget.Index)
	{
		GetId = id is null ? null : o => id((T)o),
		MappedType = typeof(T),
	};
}
