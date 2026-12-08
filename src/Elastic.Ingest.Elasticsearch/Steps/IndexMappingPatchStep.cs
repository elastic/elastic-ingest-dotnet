// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// Adds the fields of the mapping of the channel to the mapping of the index it writes to, when that index exists. Fields of another type are
/// not touched, they are provided as <see cref="BootstrapKeys.MappingConflicts"/>. An index that was only found behind the write alias is left
/// alone when the templates of this run are not the ones it was made from: the run then goes to a new index.
/// </summary>
public class IndexMappingPatchStep : BootstrapStep
{
	/// <inheritdoc />
	public override string Name => "IndexMappingPatch";

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Requires { get; } =
	[
		BootstrapKeys.Inputs,
		BootstrapKeys.ChannelHash
	];

	/// <inheritdoc />
	public override IReadOnlyCollection<ContextKey> Provides { get; } =
	[
		BootstrapKeys.MappingConflicts
	];

	// the index was only found behind the alias: if the templates of this run are not the ones it was made from, the run goes to a new index
	private static bool LeaveTheIndexAlone(BootstrapInputs inputs, string channelHash) =>
		inputs.PatchExistingIndexOnlyWithHash is { } hash && hash != channelHash;

	/// <inheritdoc />
	public override async Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		var inputs = context.Get(BootstrapKeys.Inputs);
		if (string.IsNullOrEmpty(inputs.IndexName) || inputs.GetMappingsJson is null)
			return StepOutcome.Skipped("the channel does not write to a single index with a mapping");
		if (LeaveTheIndexAlone(inputs, context.Get(BootstrapKeys.ChannelHash)))
			return StepOutcome.Skipped("the index was not made from these templates");
		var index = inputs.IndexName!;

		var get = await context.Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"{index}/_mapping", cancellationToken: ctx).ConfigureAwait(false);
		if (get.ApiCallDetails.HttpStatusCode == 404)
			return StepOutcome.Skipped("the index does not exist");
		if (!get.ApiCallDetails.HasSuccessfulStatusCode)
			return Failure(inputs, $"Failure to read the mapping of `{index}`", get);

		var delta = MappingDiff.ComputeAdditions(inputs.GetMappingsJson(), get.Body);
		context.Set(BootstrapKeys.MappingConflicts, delta.Conflicts);
		if (delta.IsEmpty)
			return StepOutcome.Succeeded();

		var put = await context
			.Transport
			.RequestAsync<StringResponse>(HttpMethod.PUT, $"{index}/_mapping", PostData.String(delta.Json!), cancellationToken: ctx)
			.ConfigureAwait(false);
		return put.ApiCallDetails.HasSuccessfulStatusCode ? StepOutcome.Succeeded() : Failure(inputs, $"Failure to patch the mapping of `{index}`", put);
	}

	private static StepOutcome Failure(BootstrapInputs inputs, string message, StringResponse response) =>
		Fail(Describe($"{message} for {inputs.TemplateWildcard}: {response}", response.ApiCallDetails), response.ApiCallDetails.OriginalException);
}
