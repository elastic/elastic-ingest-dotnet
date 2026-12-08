// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>Creates an ILM policy unless it exists. A serverless cluster has no ILM: there the step does nothing.</summary>
public class IlmPolicyStep : BootstrapStep
{
	private readonly string _policyName;
	private readonly string _policyJson;

	/// <summary>Creates the step with the JSON of the policy.</summary>
	/// <param name="policyName">The name of the policy.</param>
	/// <param name="policyJson">The policy, the value of the <c>policy</c> property of the request body.</param>
	public IlmPolicyStep(string policyName, string policyJson)
	{
		_policyName = policyName ?? throw new ArgumentNullException(nameof(policyName));
		_policyJson = policyJson ?? throw new ArgumentNullException(nameof(policyJson));
	}

	/// <summary>Creates the step with a hot phase that rolls over, and optionally a delete phase.</summary>
	/// <param name="policyName">The name of the policy.</param>
	/// <param name="hotMaxAge">The age at which the hot phase rolls over. 30 days when not given.</param>
	/// <param name="deleteMinAge">The age at which documents are deleted. Never when not given.</param>
	public IlmPolicyStep(string policyName, string? hotMaxAge, string? deleteMinAge)
	{
		_policyName = policyName ?? throw new ArgumentNullException(nameof(policyName));
		_policyJson = BuildPolicyJson(hotMaxAge, deleteMinAge);
	}

	/// <inheritdoc />
	public override string Name => $"IlmPolicy({_policyName})";

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Requires { get; } =
	[
		BootstrapKeys.IsServerless
	];

	/// <inheritdoc />
	public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		if (context.Get(BootstrapKeys.IsServerless))
			return StepOutcome.Skipped("a serverless cluster has no ILM");

		var exists = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.GET, $"_ilm/policy/{_policyName}", cancellationToken: ctx)
			.ConfigureAwait(false);
		if (exists.ApiCallDetails.HttpStatusCode is 200)
			return StepOutcome.Skipped("the policy exists");

		var body = $@"{{ ""policy"": {_policyJson} }}";
		var response = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.PUT, $"_ilm/policy/{_policyName}", PostData.String(body), cancellationToken: ctx)
			.ConfigureAwait(false);

		return response.ApiCallDetails.HasSuccessfulStatusCode
			? StepOutcome.Succeeded()
			: Fail(Describe($"Failure to create ILM policy `{_policyName}`: {response}", response.ApiCallDetails), response.ApiCallDetails.OriginalException);
	}

	private static string BuildPolicyJson(string? hotMaxAge, string? deleteMinAge)
	{
		var hotPhase = hotMaxAge != null
			? $@"""hot"": {{ ""actions"": {{ ""rollover"": {{ ""max_age"": ""{hotMaxAge}"" }} }} }}"
			: @"""hot"": { ""actions"": { ""rollover"": { ""max_age"": ""30d"" } } }";

		var deletePhase = deleteMinAge != null ? $@", ""delete"": {{ ""min_age"": ""{deleteMinAge}"", ""actions"": {{ ""delete"": {{}} }} }}" : "";

		return $@"{{ ""phases"": {{ {hotPhase}{deletePhase} }} }}";
	}
}
