// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using AwesomeAssertions;
using Elastic.Channels;
using Elastic.Ingest.ElasticAgent;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Extensions.DependencyInjection;
using Elastic.Ingest.Transport;
using Elastic.Mapping.Mappings;
using Nullean.Snapshots.PublicApi;

namespace Elastic.Ingest.PublicApi.Tests;

/// <summary>
/// The public API of the libraries as net10.0 sees it, checked against the committed snapshots in <c>.snapshots/</c>.
/// A change to it fails the test until the new snapshot is accepted (<c>SNAPSHOT_ACCEPT=1 dotnet test</c>); the <c>api/</c>
/// folder holds every target framework and is checked in CI by <c>mise run verify-api</c>.
/// </summary>
public class PublicApiTests
{
	[Test]
	public void ChannelsPublicApiIsUnchanged() => typeof(BufferOptions).Assembly.Should().MatchApiSnapshot();

	[Test]
	public void IngestTransportPublicApiIsUnchanged() => typeof(TransportChannelBase<,,,>).Assembly.Should().MatchApiSnapshot();

	[Test]
	public void IngestElasticAgentPublicApiIsUnchanged() => typeof(ElasticAgentChannel<>).Assembly.Should().MatchApiSnapshot();

	[Test]
	public void IngestElasticsearchPublicApiIsUnchanged() => typeof(BulkSenderOptions<,>).Assembly.Should().MatchApiSnapshot();

	[Test]
	public void IngestDependencyInjectionPublicApiIsUnchanged() => typeof(ChannelLoggingExtensions).Assembly.Should().MatchApiSnapshot();

	[Test]
	public void MappingPublicApiIsUnchanged() => typeof(MappingsBuilder<>).Assembly.Should().MatchApiSnapshot();
}
