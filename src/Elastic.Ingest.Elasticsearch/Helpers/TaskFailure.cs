// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;

namespace Elastic.Ingest.Elasticsearch.Helpers;

internal static class TaskFailure
{
	/// <summary>
	/// A server task that finished with an error or with failed documents did not do what it was started for. The step that waited for it
	/// fails with it instead of going on to the next one: a reindex that lost documents is followed by an alias switch to the index it filled.
	/// </summary>
	internal static void ThrowIfFailed(string label, bool completed, string? error)
	{
		if (completed && !string.IsNullOrEmpty(error))
			throw new InvalidOperationException($"The task '{label}' completed with failures: {error}");
	}

	/// <summary>
	/// The answer of a call that makes a run's result visible, such as an alias switch or a refresh: when it did not succeed, the run did not
	/// finish, and says so instead of reporting a success to its caller.
	/// </summary>
	internal static void Require(bool succeeded, string what)
	{
		if (!succeeded)
			throw new InvalidOperationException($"The {what} did not succeed.");
	}
}
