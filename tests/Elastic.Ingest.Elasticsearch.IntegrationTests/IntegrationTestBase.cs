// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using AwesomeAssertions;
using System.Threading.Tasks;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.IntegrationTests;

public abstract class IntegrationTestBase(IngestionCluster cluster) : IntegrationTestBase<IngestionCluster>(cluster);

public abstract class IntegrationTestBase<TCluster>(TCluster cluster)
	where TCluster : IngestionCluster
{
	protected TCluster Cluster { get; } = cluster;

	/// <summary>
	/// A <see cref="DistributedTransport"/> on Elastic.Transport 2.0 that every test uses. The tests do not use
	/// Elastic.Clients.Elasticsearch: no released client is built on transport 2.0 yet (its response builders still return
	/// <c>Task</c>, so creating its settings throws a <see cref="TypeLoadException"/>), and the few calls the tests made through it
	/// are the helpers below.
	/// </summary>
	protected ITransport Transport
	{
		get
		{
			if (_transport is not null)
				return _transport;

			var config = new TransportConfigurationDescriptor(new StaticNodePool(Cluster.NodesUris()))
				.DisableDirectStreaming()
				.ServerCertificateValidationCallback(CertificateValidations.AllowAll)
				.RequestTimeout(TimeSpan.FromSeconds(30));

			if (Cluster.ExternalApiKey is not null)
				config.Authentication(new ApiKey(Cluster.ExternalApiKey));

			_transport = new DistributedTransport(config);
			EnsureDefaultPipelinesAsync(_transport).GetAwaiter().GetResult();
			return _transport;
		}
	}
	private ITransport? _transport;

	/// <summary>
	/// The mapping contexts of the tests configure <c>index.default_pipeline</c> (<c>products-default-pipeline</c>, <c>logs-default-pipeline</c>).
	/// Elasticsearch rejects a document, with a 400, when the default pipeline of its index does not exist, so the pipelines are created, empty, once per transport.
	/// </summary>
	private static async Task EnsureDefaultPipelinesAsync(ITransport transport)
	{
		foreach (var pipeline in new[] { "products-default-pipeline", "logs-default-pipeline" })
		{
			var response = await transport.RequestAsync<StringResponse>(HttpMethod.PUT, $"/_ingest/pipeline/{pipeline}",
				PostData.String("""{"description":"an empty pipeline for the integration tests","processors":[]}""")).ConfigureAwait(false);
			response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue("the default pipeline {0} could not be created: {1}", pipeline, response.Body);
		}
	}

	/// <summary>The index as <c>GET /{index}</c> answers, or <c>null</c> when it does not exist.</summary>
	protected async Task<JsonElement?> GetIndexAsync(string index)
	{
		var response = await Transport.RequestAsync<StringResponse>(HttpMethod.GET, $"/{index}").ConfigureAwait(false);
		if (response.ApiCallDetails.HttpStatusCode == 404)
			return null;
		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue("{0}", response.Body);
		return JsonDocument.Parse(response.Body).RootElement.GetProperty(index).Clone();
	}

	/// <summary>The name of the lifecycle policy in the settings of an index, when there is one.</summary>
	protected static string? LifecycleName(JsonElement index) =>
		index.TryGetProperty("settings", out var settings) && settings.TryGetProperty("index", out var i) && i.TryGetProperty("lifecycle", out var l) && l.TryGetProperty("name", out var n)
			? n.GetString()
			: null;

	protected async Task RefreshIndexAsync(string index)
	{
		var response = await Transport.RequestAsync<StringResponse>(HttpMethod.POST, $"/{index}/_refresh").ConfigureAwait(false);
		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue("{0}", response.Body);
	}

	/// <summary>Searches <paramref name="index"/> with a request body and reads the parts the tests assert on.</summary>
	protected async Task<SearchResult<T>> SearchAsync<T>(string index, string body = "{}")
	{
		var response = await Transport.RequestAsync<StringResponse>(HttpMethod.POST, $"/{index}/_search?track_total_hits=true", PostData.String(body)).ConfigureAwait(false);
		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue("{0}", response.Body);
		return new SearchResult<T>(JsonDocument.Parse(response.Body).RootElement.Clone());
	}

	protected sealed class SearchResult<T>(JsonElement root)
	{
		private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

		public long Total => root.GetProperty("hits").GetProperty("total").GetProperty("value").GetInt64();

		public IReadOnlyList<string> HitIndices => root.GetProperty("hits").GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("_index").GetString()!).ToList();

		public IReadOnlyList<T> Documents => root.GetProperty("hits").GetProperty("hits").EnumerateArray()
			.Select(h => h.GetProperty("_source").Deserialize<T>(Options)!).ToList();

		public double? Max(string aggregation) =>
			root.TryGetProperty("aggregations", out var aggs) && aggs.TryGetProperty(aggregation, out var agg) && agg.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
				? v.GetDouble()
				: null;

		/// <summary>The buckets of a terms aggregation on a numeric or date field: the key and the document count.</summary>
		public IReadOnlyList<(long Key, long DocCount)> Terms(string aggregation) =>
			root.GetProperty("aggregations").GetProperty(aggregation).GetProperty("buckets").EnumerateArray()
				.Select(b => (b.GetProperty("key").GetInt64(), b.GetProperty("doc_count").GetInt64())).ToList();
	}

	/// <summary>
	/// Deletes indices, data streams, index templates, and component templates
	/// matching the given prefix. Safe for serverless clusters (avoids wildcard
	/// index deletion by resolving concrete index names first).
	/// </summary>
	protected async Task CleanupPrefixAsync(string prefix)
	{
		var transport = Transport;

		await transport.RequestAsync<StringResponse>(
			HttpMethod.DELETE, $"/_data_stream/{prefix}-*", cancellationToken: default
		).ConfigureAwait(false);

		// Delete the exact-name index (e.g. "reindex-dst") which the wildcard pattern won't match
		await transport.RequestAsync<StringResponse>(
			HttpMethod.DELETE, $"/{prefix}?ignore_unavailable=true", cancellationToken: default
		).ConfigureAwait(false);

		await DeleteConcreteIndicesAsync(transport, $"{prefix}-*");

		await transport.RequestAsync<StringResponse>(
			HttpMethod.DELETE, $"/_index_template/{prefix}*",
			cancellationToken: default
		).ConfigureAwait(false);

		await transport.RequestAsync<StringResponse>(
			HttpMethod.DELETE, $"/_component_template/{prefix}*",
			cancellationToken: default
		).ConfigureAwait(false);
	}

	private static async Task DeleteConcreteIndicesAsync(ITransport transport, string pattern)
	{
		var resolve = await transport.RequestAsync<StringResponse>(
			HttpMethod.GET, $"/_resolve/index/{pattern}",
			cancellationToken: default
		).ConfigureAwait(false);

		if (!resolve.ApiCallDetails.HasSuccessfulStatusCode || string.IsNullOrEmpty(resolve.Body))
			return;

		try
		{
			using var doc = JsonDocument.Parse(resolve.Body);
			var indices = doc.RootElement
				.GetProperty("indices")
				.EnumerateArray()
				.Select(e => e.GetProperty("name").GetString())
				.Where(n => !string.IsNullOrEmpty(n))
				.ToList();

			foreach (var index in indices)
			{
				await transport.RequestAsync<StringResponse>(
					HttpMethod.DELETE, $"/{index}?ignore_unavailable=true",
					cancellationToken: default
				).ConfigureAwait(false);
			}
		}
		catch
		{
			// Resolve API may not be available; fall back to best effort
		}
	}
}
