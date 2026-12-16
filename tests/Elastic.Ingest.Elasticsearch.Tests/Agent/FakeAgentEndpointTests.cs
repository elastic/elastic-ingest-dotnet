// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Agent;

public class FakeAgentEndpointTests
{
	[Test]
	public void APortThatWasTakenBeforeTheListenerBoundItIsReplaced()
	{
		// the port the endpoint is offered first is in use, as when another test took it after it was found
		using var first = new FakeAgentEndpoint();
		var offered = 0;

		using var endpoint = new FakeAgentEndpoint(pickPort: () =>
		{
			offered++;
			if (offered == 1)
				return first.Port;
			var l = new TcpListener(IPAddress.Loopback, 0);
			l.Start();
			var port = ((IPEndPoint)l.LocalEndpoint).Port;
			l.Stop();
			return port;
		});

		offered.Should().Be(2);
		endpoint.Port.Should().NotBe(first.Port);
	}
}
