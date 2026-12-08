// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Ingest.Elasticsearch.Tests.Cluster;
using Elastic.Transport;
using TUnit.Core;

namespace Elastic.Ingest.Elasticsearch.Tests.Steps;

/// <summary>
/// The inference endpoint step on its own: it creates the ELSER endpoint when there is none, leaves one that exists, and fails when it was told
/// the endpoint is there and it is not. The create path runs on the model cluster; the other two also run, read only, on the cluster named by
/// <c>INGEST_PARITY_URL</c> and <c>INGEST_PARITY_API_KEY</c> when they are set.
/// </summary>
public class InferenceEndpointStepTests
{
	private const string Id = "my-elser";

	private static string PutPath(ModelCluster c) =>
		c.Requests.Where(r => r.Method == "PUT" && r.Path.Contains("_inference")).Select(r => r.Path).SingleOrDefault() ?? "";

	[Test]
	public async Task ACreatedEndpointIsNotCreatedAgain()
	{
		var c = new ModelCluster();
		var context = new IngestContext(c.Transport);

		var first = await new InferenceEndpointStep(Id).RunAsync(context);
		first.Result.Should().Be(StepResult.Succeeded);
		PutPath(c).Should().EndWith($"_inference/sparse_embedding/{Id}");

		var second = await new InferenceEndpointStep(Id).RunAsync(context);
		second.Result.Should().Be(StepResult.Skipped, "the endpoint exists now");
		c.Requests.Count(r => r.Method == "PUT" && r.Path.Contains("_inference")).Should().Be(1, "it was created once");
	}

	[Test]
	public async Task APreexistingEndpointIsLeftAlone()
	{
		var c = new ModelCluster();
		var context = new IngestContext(c.Transport);
		_ = await new InferenceEndpointStep(Id).RunAsync(context);

		var outcome = await new InferenceEndpointStep(Id, usePreexisting: true).RunAsync(context);

		outcome.Result.Should().Be(StepResult.Skipped);
		c.Requests.Count(r => r.Method == "PUT" && r.Path.Contains("_inference")).Should().Be(1);
	}

	[Test]
	public async Task AMissingPreexistingEndpointFailsAndCreatesNothing()
	{
		var c = new ModelCluster();

		var outcome = await new InferenceEndpointStep(Id, usePreexisting: true).RunAsync(new IngestContext(c.Transport));

		outcome.Result.Should().Be(StepResult.Failed);
		c.Requests.Should().NotContain(r => r.Method == "PUT");
	}

	private static ITransport? Real()
	{
		var url = Environment.GetEnvironmentVariable("INGEST_PARITY_URL");
		var key = Environment.GetEnvironmentVariable("INGEST_PARITY_API_KEY");
		return string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key)
			? null
			: new DistributedTransport(new TransportConfigurationDescriptor(new SingleNodePool(new Uri(url))).Authentication(new ApiKey(key)));
	}

	[Test]
	public async Task OnARealClusterAnExistingEndpointIsSkippedAndAMissingOneFailsWhenItShouldExist()
	{
		var real = Real();
		if (real is null)
			return;
		var context = new IngestContext(real);

		// the preconfigured ELSER endpoint of serverless: nothing is created, whether or not the step was told it exists
		(await new InferenceEndpointStep(".elser-2-elastic", usePreexisting: true).RunAsync(context)).Result.Should().Be(StepResult.Skipped);
		(await new InferenceEndpointStep(".elser-2-elastic").RunAsync(context)).Result.Should().Be(StepResult.Skipped);

		var missing = await new InferenceEndpointStep("ingest-test-no-such-endpoint", usePreexisting: true).RunAsync(context);
		missing.Result.Should().Be(StepResult.Failed);
	}
}
