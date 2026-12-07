// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information
using System.Threading;
using System.Threading.Tasks;
using Elastic.Ingest.Transport;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

public abstract partial class IngestChannelBase<TDocument, TChannelOptions> where TChannelOptions : IngestChannelOptionsBase<TDocument> where TDocument : class
{
	/// <summary> A unique hash calculated when <see cref="BootstrapElasticsearchAsync"/> is called</summary>
	public string ChannelHash { get; protected set; } = string.Empty;

	/// <summary>
	/// Bootstrap the target: runs the steps of the bootstrap plan, which register the appropriate index and component templates.
	/// </summary>
	/// <param name="bootstrapMethod">Either None (no bootstrapping), Silent (quiet exit), Failure (throw exceptions)</param>
	/// <param name="ctx"></param>
	public abstract Task<bool> BootstrapElasticsearchAsync(BootstrapMethod bootstrapMethod, CancellationToken ctx = default);

	/// The indices and/o datastreams to refresh as part of this implementation
	protected abstract string RefreshTargets { get; }

	/// Refresh all targets that were written too
	public async Task<bool> RefreshAsync(CancellationToken ctx = default)
	{
		var url = $"{RefreshTargets}/_refresh?allow_no_indices=true&ignore_unavailable=true";
		var refresh = await Options.Transport.RequestAsync<RefreshResponse>(HttpMethod.POST, url, PostData.Empty, ctx).ConfigureAwait(false);
		var statusCode = refresh.ApiCallDetails.HttpStatusCode;
		return statusCode is 200;
	}
}
