// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Helpers;

/// <summary>
/// Questions a run asks the cluster about what exists before it decides what to do. Only a 404 means "no": any other answer that is not a
/// 200 means the cluster did not say, and a run that takes that for "no" builds a new index next to the one it did not find and loses
/// what the old one held.
/// </summary>
internal static class Probe
{
	internal static async Task<bool> ExistsAsync(ITransport transport, string target, CancellationToken ctx)
	{
		var head = await transport.HeadAsync(target, ctx).ConfigureAwait(false);
		return Interpret(head.ApiCallDetails, target);
	}

	internal static bool Interpret(ApiCallDetails details, string what) => details.HttpStatusCode switch
	{
		200 => true,
		404 => false,
		_ =>
			throw new InvalidOperationException(
				$"Could not tell whether '{what}' exists, the cluster answered {(details.HttpStatusCode is { } code ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : "nothing")}.",
				details.OriginalException
			)
	};
}
