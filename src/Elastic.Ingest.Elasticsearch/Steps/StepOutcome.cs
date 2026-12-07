// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>How a step ended.</summary>
public enum StepResult
{
	/// <summary>The step did its work and set every key it provides.</summary>
	Succeeded,

	/// <summary>The step found there was nothing to do. It set none of the keys it provides.</summary>
	Skipped,

	/// <summary>The step could not do its work.</summary>
	Failed
}

/// <summary>What a step reports to the plan that runs it.</summary>
public readonly struct StepOutcome
{
	private StepOutcome(StepResult result, string? message, Exception? error)
	{
		Result = result;
		Message = message;
		Error = error;
	}

	/// <summary>How the step ended.</summary>
	public StepResult Result { get; }

	/// <summary>Why the step failed or skipped, for messages.</summary>
	public string? Message { get; }

	/// <summary>The exception behind a failure, when there is one.</summary>
	public Exception? Error { get; }

	/// <summary>The step did its work.</summary>
	public static StepOutcome Succeeded() => new(StepResult.Succeeded, null, null);

	/// <summary>The step had nothing to do.</summary>
	/// <param name="reason">Why, for messages.</param>
	public static StepOutcome Skipped(string? reason = null) => new(StepResult.Skipped, reason, null);

	/// <summary>The step failed.</summary>
	/// <param name="message">What failed.</param>
	/// <param name="error">The exception behind it.</param>
	public static StepOutcome Failed(string message, Exception? error = null) => new(StepResult.Failed, message, error);
}
