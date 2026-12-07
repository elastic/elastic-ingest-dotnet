// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Elasticsearch.Steps;

namespace Elastic.Ingest.Elasticsearch.Tests.Steps;

/// <summary>A step whose work is a delegate, and that records that it ran.</summary>
public sealed class FakeStep(
	string name,
	Func<IngestContext, CancellationToken, Task<StepOutcome>>? run = null,
	IEnumerable<ContextKey>? requires = null,
	IEnumerable<ContextKey>? provides = null
) : IIngestStep
{
	public int Runs { get; private set; }

	public string Name { get; } = name;

	public IReadOnlyCollection<ContextKey> Requires { get; } = (requires ?? []).ToArray();

	public IReadOnlyCollection<ContextKey> Provides { get; } = (provides ?? []).ToArray();

	public bool MutatesCluster => false;

	public Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default)
	{
		Runs++;
		return run is null ? Task.FromResult(StepOutcome.Succeeded()) : run(context, ctx);
	}

	/// <summary>A step that sets each of its provided keys to its name and succeeds.</summary>
	public static FakeStep Providing(string name, ContextKey<string> key, IEnumerable<ContextKey>? requires = null) =>
		new(name, (c, _) =>
		{
			c.Set(key, name);
			return Task.FromResult(StepOutcome.Succeeded());
		}, requires, [key]);
}
