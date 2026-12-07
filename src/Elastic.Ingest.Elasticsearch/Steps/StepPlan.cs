// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Linq;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>
/// An ordered list of steps whose order was checked when it was built: step names are unique, and every key a step requires is provided by
/// a step before it or is available from the start.
/// </summary>
public sealed class StepPlan
{
	private StepPlan(IReadOnlyList<IIngestStep> steps) => Steps = steps;

	/// <summary>The steps, in the order they run.</summary>
	public IReadOnlyList<IIngestStep> Steps { get; }

	/// <summary>Creates a plan of steps that need nothing from the context but the transport.</summary>
	/// <exception cref="ArgumentException">The steps are not in a valid order.</exception>
	public static StepPlan Create(params IIngestStep[] steps) => Create([], steps);

	/// <summary>Creates a plan.</summary>
	/// <param name="available">The keys that are set before the first step runs.</param>
	/// <param name="steps">The steps, in the order they run.</param>
	/// <exception cref="ArgumentException">The steps are not in a valid order.</exception>
	public static StepPlan Create(IEnumerable<ContextKey> available, IEnumerable<IIngestStep> steps)
	{
		var list = (steps ?? throw new ArgumentNullException(nameof(steps))).ToList();
		var provided = new HashSet<ContextKey>(available ?? throw new ArgumentNullException(nameof(available)));
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var step in list)
		{
			if (step is null)
				throw new ArgumentException("A step is null.", nameof(steps));
			if (!names.Add(step.Name))
				throw new ArgumentException($"The step name '{step.Name}' is used twice: a name is unique within a plan.", nameof(steps));
			foreach (var key in step.Requires)
				if (!provided.Contains(key))
					throw new ArgumentException($"The step '{step.Name}' requires '{key.Name}', which no step before it provides.", nameof(steps));
			foreach (var key in step.Provides)
				provided.Add(key);
		}
		return new StepPlan(list);
	}
}
