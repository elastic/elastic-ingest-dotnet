// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Text.Json.Serialization.Metadata;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch.Bulk;

/// <summary>Options for a <see cref="BulkSender{TItem,TBody}"/>. Does not depend on <c>Elastic.Mapping</c>.</summary>
/// <typeparam name="TItem">The item the action and body are derived from.</typeparam>
/// <typeparam name="TBody">The type serialized as the document.</typeparam>
public sealed class BulkSenderOptions<TItem, TBody>
{
	/// <summary>The transport to send the <c>_bulk</c> request over.</summary>
	public required ITransport Transport { get; init; }

	/// <summary>Produces the action line for each item.</summary>
	public required Func<TItem, BulkAction> Action { get; init; }

	/// <summary>Produces the document for each item. Not called for <see cref="BulkActionKind.Delete"/>.</summary>
	public required Func<TItem, TBody> Body { get; init; }

	/// <summary>The serialization metadata for <typeparamref name="TBody"/>, resolved once. Use a source generated context for AOT.</summary>
	public required JsonTypeInfo<TBody> BodyTypeInfo { get; init; }

	/// <summary>When set requests go to <c>{Target}/_bulk</c> and actions may omit their index.</summary>
	public string? Target { get; init; }

	/// <summary>
	/// Sets the <c>refresh</c> parameter of every <c>_bulk</c> request, so documents are searchable when the call returns.
	/// Defaults to <c>null</c>: the parameter is not sent and Elasticsearch refreshes on the index's own interval.
	/// </summary>
	public BulkRefresh? Refresh { get; init; }

	/// <summary>
	/// The client side timeout of every <c>_bulk</c> request (<see cref="IRequestConfiguration.RequestTimeout"/>), layered on top of the transport's own configuration.
	/// Defaults to <c>null</c>: the transport's request timeout applies.
	/// <para>This is not Elasticsearch's server side <c>timeout</c> parameter, which limits how long the cluster waits for active shards or mapping updates.</para>
	/// </summary>
	public TimeSpan? RequestTimeout { get; init; }

	private Track _returnItemIdentity;

	/// <summary>
	/// The identity fields every response reports for each item, for example <c>Track.Id | Track.Index</c>. Defaults to <see cref="Track.None"/>: none.
	/// <para><see cref="Track.Id"/> is the only way to learn an id Elasticsearch generated (an <c>index</c> or <c>create</c> action without an id),
	/// <see cref="Track.Index"/> the only way to learn the concrete index behind an alias (<see cref="BulkAction.WithRequireAlias"/>) or a data stream.</para>
	/// <para>Applies to every request the sender issues. Each field costs: an item that carries an id is its own object plus the id string, and the response
	/// gets larger. Request only what you use. An index name is reused across the items of a response, so <see cref="Track.Index"/> is the cheaper one.</para>
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The value contains flags other than <see cref="Track.Id"/>, <see cref="Track.Index"/> and <see cref="Track.FailureStore"/>.</exception>
	public Track ReturnItemIdentity
	{
		get => _returnItemIdentity;
		init
		{
			if ((value & ~IngestChannelStatics.AllTrack) != 0)
				throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown Track flags.");
			_returnItemIdentity = value;
		}
	}

	/// <summary>
	/// The ingest pipeline every document goes through, sent as the <c>pipeline</c> parameter of every <c>_bulk</c> request.
	/// <c>"_none"</c> turns the index's default pipeline off. Defaults to <c>null</c>: nothing is sent.
	/// </summary>
	/// <exception cref="ArgumentException">The value is empty or whitespace.</exception>
	public string? Pipeline { get; init; }

	private TimeSpan? _serverTimeout;

	/// <summary>
	/// Sends <c>timeout</c> of every <c>_bulk</c> request: how long Elasticsearch waits for the active shards and for dynamic mapping updates before it gives up on an item.
	/// Defaults to <c>null</c>: nothing is sent and the server uses 1 minute.
	/// <para>This is not the client side request timeout, see <see cref="RequestTimeout"/>: keep that one longer, or the client gives up first.</para>
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The value is less than a millisecond.</exception>
	public TimeSpan? ServerTimeout
	{
		get => _serverTimeout;
		init => _serverTimeout = value is null ? null : TimeSpan.FromMilliseconds(IngestChannelStatics.ValidateServerTimeout(value, nameof(value)));
	}

	private string? _waitForActiveShards;

	/// <summary>
	/// Sends <c>wait_for_active_shards</c> of every <c>_bulk</c> request: <c>"all"</c> or the number of shard copies, for example <c>"2"</c>, that must be active before a write goes ahead.
	/// Defaults to <c>null</c>: nothing is sent and the index setting applies (one, the primary).
	/// </summary>
	/// <exception cref="ArgumentException">The value is neither <c>"all"</c> nor a number.</exception>
	public string? WaitForActiveShards
	{
		get => _waitForActiveShards;
		init => _waitForActiveShards = IngestChannelStatics.ValidateWaitForActiveShards(value, nameof(value));
	}

	private string? _routing;

	/// <summary>
	/// Sends <c>routing</c> of every <c>_bulk</c> request: the routing value of every action that sets none of its own, see <see cref="BulkAction.WithRouting"/>. Defaults to <c>null</c>: nothing is sent.
	/// </summary>
	/// <exception cref="ArgumentException">The value is empty.</exception>
	public string? Routing { get => _routing; init => _routing = IngestChannelStatics.ValidateRouting(value, nameof(value)); }

	/// <summary>
	/// When <c>true</c> sends <c>require_alias=true</c>: an action whose index is not an existing alias fails instead of creating an index. Defaults to <c>false</c>: nothing is sent.
	/// <see cref="BulkAction.WithRequireAlias"/> asks for single documents.
	/// </summary>
	public bool RequireAlias { get; init; }

	/// <summary>
	/// When <c>true</c> sends <c>require_data_stream=true</c>: an action that would create a plain index because no data stream
	/// template matches fails instead. Defaults to <c>false</c>: nothing is sent.
	/// </summary>
	public bool RequireDataStream { get; init; }

	/// <summary>
	/// Sends <c>include_source_on_error</c>: whether Elasticsearch puts a part of the document in the error of an item it could not parse.
	/// Defaults to <c>null</c>: nothing is sent and Elasticsearch decides (it includes the source).
	/// <para>The source can hold sensitive data, and the error reaches <see cref="Serialization.BulkResponseItem.Error"/>, your callbacks and your logs.</para>
	/// </summary>
	public bool? IncludeSourceOnError { get; init; }

	/// <summary>
	/// When <c>true</c> sends <c>list_executed_pipelines=true</c>: Elasticsearch lists the ingest pipelines that ran for every <c>index</c> and <c>create</c>
	/// item. They reach <see cref="Serialization.BulkResponseItem.ExecutedPipelines"/> when <see cref="ReturnItemIdentity"/> contains
	/// <see cref="Track.ExecutedPipelines"/>. Defaults to <c>false</c>: nothing is sent. <see cref="BulkAction.WithListExecutedPipelines"/> asks for single documents.
	/// </summary>
	public bool ListExecutedPipelines { get; init; }

	/// <summary>
	/// When <c>true</c> (the default) documents are serialized with the same <see cref="System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault"/>
	/// default that channels use, so output is identical to a channel. This overrides a <c>DefaultIgnoreCondition</c> set on the
	/// serializer context (per property <c>[JsonIgnore(Condition = ...)]</c> attributes still apply).
	/// Set to <c>false</c> to serialize exactly as <see cref="BodyTypeInfo"/> is configured.
	/// </summary>
	public bool ApplyLibrarySerializerDefaults { get; init; } = true;

	/// <summary>The retry policy, defaults to <see cref="BulkRetryPolicy.None"/>.</summary>
	public BulkRetryPolicy Retry { get; init; } = BulkRetryPolicy.None;

	/// <summary>
	/// The clock the backoff between retries runs on. Defaults to <see cref="System.TimeProvider.System"/>, the same as a channel's
	/// <c>BufferOptions.TimeProvider</c>. Pass a <c>FakeTimeProvider</c> in a test and a backoff takes as long as the test says.
	/// </summary>
	public TimeProvider? TimeProvider { get; init; }
}
