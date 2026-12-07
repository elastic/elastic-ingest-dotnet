// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// One unit of work against the cluster. A step says which keys of the <see cref="IngestContext"/> it needs and which it fills in, so that a
/// <see cref="StepPlan"/> can check the order of its steps when it is built instead of when it runs.
/// </summary>
public interface IIngestStep
{
	/// <summary>The name of the step, unique within a plan.</summary>
	string Name { get; }

	/// <summary>The keys that must be set before the step runs.</summary>
	IReadOnlyCollection<ContextKey> Requires { get; }

	/// <summary>The keys the step sets when it succeeds. A step that skips sets none of them.</summary>
	IReadOnlyCollection<ContextKey> Provides { get; }

	/// <summary>Whether the step changes the cluster. A workflow can drain its writers before the first of these.</summary>
	bool MutatesCluster { get; }

	/// <summary>Runs the step.</summary>
	/// <param name="context">What the steps of the plan share.</param>
	/// <param name="ctx">Cancels the step.</param>
	Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default);
}
