// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Steps;

/// <summary>The base of the bootstrap steps: they all need the inputs, and they fail the same way.</summary>
public abstract class BootstrapStep : IIngestStep
{
	private static readonly IReadOnlyCollection<ContextKey> NoKeys = [];

	/// <inheritdoc />
	public abstract string Name { get; }

	/// <inheritdoc />
	public virtual IReadOnlyCollection<ContextKey> Requires { get; } =
	[
		BootstrapKeys.Inputs
	];

	/// <inheritdoc />
	public virtual IReadOnlyCollection<ContextKey> Provides => NoKeys;

	/// <inheritdoc />
	public virtual bool MutatesCluster => true;

	/// <inheritdoc />
	public abstract Task<StepOutcome> RunAsync(IngestContext context, CancellationToken ctx = default);

	/// <summary>A failure that is thrown as an exception with the message, and the exception behind it, when the method is <see cref="BootstrapMethod.Failure"/>.</summary>
	protected static StepOutcome Fail(string message, Exception? inner = null) => StepOutcome.Failed(message, new Exception(message, inner));

	/// <summary>
	/// The message of a failed request, with the way out when the cluster refused the credentials: a channel whose key cannot manage templates
	/// and indices is told to say that it does not bootstrap.
	/// </summary>
	internal static string Describe(string message, ApiCallDetails details) =>
		details.HttpStatusCode is 401 or 403
			? $"{message} Elasticsearch refused the request ({details.HttpStatusCode}): these credentials cannot manage templates and indices. If they are managed elsewhere, set BootstrapMethod.None on the channel options."
			: message;
}
