// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>Creates the ELSER inference endpoint a semantic mapping refers to, or checks that one you made exists.</summary>
public class InferenceEndpointStep : BootstrapStep
{
	private readonly string _inferenceId;
	private readonly int _numThreads;
	private readonly bool _usePreexisting;
	private readonly TimeSpan? _createTimeout;

	/// <summary>Creates the step.</summary>
	/// <param name="inferenceId">The id of the inference endpoint.</param>
	/// <param name="numThreads">The number of threads of the ELSER deployment.</param>
	/// <param name="usePreexisting">Whether the endpoint must already exist: the step then fails instead of creating it.</param>
	/// <param name="createTimeout">How long to wait for the endpoint to be created.</param>
	public InferenceEndpointStep(string inferenceId, int numThreads = 1, bool usePreexisting = false, TimeSpan? createTimeout = null)
	{
		_inferenceId = inferenceId;
		_numThreads = numThreads;
		_usePreexisting = usePreexisting;
		_createTimeout = createTimeout;
	}

	/// <inheritdoc />
	public override string Name => $"InferenceEndpoint({_inferenceId})";

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Requires { get; } = [];

	/// <inheritdoc />
	public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		var exists = await context.Transport.GetAsync<VoidResponse>($"_inference/sparse_embedding/{_inferenceId}", ctx).ConfigureAwait(false);

		if (exists.ApiCallDetails.HttpStatusCode == 200 && _usePreexisting)
			return StepOutcome.Skipped("the endpoint exists");

		if (exists.ApiCallDetails.HttpStatusCode != 200 && !_usePreexisting)
			return await CreateElserInferenceAsync(context, ctx).ConfigureAwait(false);

		if (exists.ApiCallDetails.HttpStatusCode == 200)
			return StepOutcome.Skipped("the endpoint exists");

		return Fail(Describe($"Expected inference id {_inferenceId} to exist: {exists}", exists.ApiCallDetails), exists.ApiCallDetails.OriginalException);
	}

	private async Task<StepOutcome> CreateElserInferenceAsync(IngestContext context, CancellationToken ctx)
	{
		var data = ElserInferenceEndpointJson();
		var timeout = _createTimeout ?? RequestConfiguration.DefaultRequestTimeout;
		var response = await context
			.Transport
			.PutAsync<StringResponse>($"_inference/sparse_embedding/{_inferenceId}", PostData.String(data), timeout, ctx)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode
			? StepOutcome.Succeeded()
			: Fail(Describe($"Failure creating inference id {_inferenceId}: {response}", response.ApiCallDetails), response.ApiCallDetails.OriginalException);
	}

	// language=json
	private string ElserInferenceEndpointJson() =>
		$$"""
		{
		  "service": "elser",
		  "service_settings": {
		    "adaptive_allocations": {
		      "enabled": true,
		      "min_number_of_allocations": 3,
		      "max_number_of_allocations": 10
		    },
		    "num_threads": {{_numThreads:N0}}
		  }
		}
		""";
}
