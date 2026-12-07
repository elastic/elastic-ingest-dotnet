// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#pragma warning disable CA2263 // the generic GetTypeInfo exists on net11.0 only
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.DataStreams;
using Elastic.Transport;
using TUnit.Core;
namespace Elastic.Ingest.Elasticsearch.Tests.Bulk;
public record ContextOrderDoc(string FirstName);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ContextOrderDoc))]
public partial class ContextOrderContext : JsonSerializerContext;
public class SerializerContextOrderTests
{
	[Test]
	public void TheCallersContextIsAskedBeforeReflection()
	{
		var o = new IngestChannelOptions<ContextOrderDoc>(new DistributedTransport(new TransportConfiguration(new SingleNodePool(new System.Uri("http://localhost:1")))), TestSetup.DataStreamContext<ContextOrderDoc>());
		o.SerializerContext = ContextOrderContext.Default;
		o.SerializerOptions.GetTypeInfo(typeof(ContextOrderDoc)).OriginatingResolver.Should().BeSameAs(ContextOrderContext.Default);
	}

	[Test]
	public void TheCallersContextsAreAskedBeforeReflection()
	{
		var o = new IngestChannelOptions<ContextOrderDoc>(new DistributedTransport(new TransportConfiguration(new SingleNodePool(new System.Uri("http://localhost:1")))), TestSetup.DataStreamContext<ContextOrderDoc>());
		o.SerializerContexts = [ContextOrderContext.Default];
		o.SerializerOptions.GetTypeInfo(typeof(ContextOrderDoc)).OriginatingResolver.Should().BeSameAs(ContextOrderContext.Default);
	}
}
