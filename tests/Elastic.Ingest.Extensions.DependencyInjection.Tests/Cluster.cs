// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Ingest.Elasticsearch.Tests;
using Elastic.Mapping;
using Elastic.Transport;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Components;

namespace Elastic.Ingest.Extensions.DependencyInjection.Tests;

/// <summary>A transport that answers as a cluster would, and a mapping context for a document that goes to one index.</summary>
public static class Cluster
{
	public static ITransport CreateClient(Func<VirtualCluster, VirtualCluster> setup) =>
		setup(Virtual.Elasticsearch.Bootstrap(numberOfNodes: 1).Ping(c => c.SucceedAlways()))
			.StaticNodePool()
			.Settings(s => s.DisablePing().EnableDebugMode())
			.RequestHandler;

	public static ElasticsearchTypeContext IndexContext<T>(string writeTarget = "testdocument") => new(
		() => "{}", () => "{}", () => "{}", "hash", "settings-hash", "mappings-hash",
		new IndexStrategy { WriteTarget = writeTarget },
		new SearchStrategy(),
		EntityTarget.Index)
	{
		MappedType = typeof(T),
	};
}
