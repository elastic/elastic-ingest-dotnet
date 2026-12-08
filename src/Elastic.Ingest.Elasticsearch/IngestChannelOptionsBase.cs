// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Ingest.Transport;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// Base options implementation for <see cref="IngestChannelBase{TEvent,TChannelOptions}"/> implementations
/// </summary>
public abstract class IngestChannelOptionsBase<TEvent> : TransportChannelOptionsBase<TEvent, BulkResponse, BulkResponseItem>
{
	/// <inheritdoc cref="IngestChannelBase{TEvent,TChannelOptions}"/>
	protected IngestChannelOptionsBase(ITransport transport) : base(transport)
	{ }

	/// <summary>
	/// What the channel does about its templates and index. The default, <see cref="Elasticsearch.BootstrapMethod.Failure"/>, makes the channel
	/// bootstrap itself, once, before its first export: nothing happens when the channel is constructed, nothing blocks, and writes are buffered
	/// while the bootstrap runs. A bootstrap that fails rejects the items of the export that asked for it, through the callbacks, and the next
	/// export tries again. <see cref="Elasticsearch.BootstrapMethod.Silent"/> ignores a failed bootstrap and exports anyway.
	/// <see cref="Elasticsearch.BootstrapMethod.None"/> never bootstraps: the templates and indices are managed elsewhere, or the credentials
	/// cannot manage them.
	/// <para>
	/// A successful call of <see cref="IngestChannelBase{TEvent,TChannelOptions}.BootstrapElasticsearchAsync"/> counts: the channel does not
	/// bootstrap a second time. Call it at startup to fail fast.
	/// </para>
	/// </summary>
	public BootstrapMethod BootstrapMethod { get; set; } = BootstrapMethod.Failure;

	/// <summary>
	/// Export option, Optionally provide a custom write implementation for <typeparamref name="TEvent"/>
	/// </summary>
	public IElasticsearchEventWriter<TEvent>? EventWriter { get; set; }

#if NETSTANDARD2_1_OR_GREATER || NET8_0_OR_GREATER
	/// <summary>
	/// Expert option,
	/// This will eagerly serialize to <see cref="ReadOnlyMemory{TEvent}"/> and use <see cref="PostData.ReadOnlyMemory"/>, and call
	/// <see cref="IElasticsearchEventWriter{TEvent}.WriteToArrayBuffer"/> of a custom <see cref="EventWriter"/>.
	/// If false (default) and the <see cref="EventWriter"/> has a <see cref="IElasticsearchEventWriter{TEvent}.WriteToStreamAsync"/>, the channel
	/// uses <see cref="PostData.StreamHandler{T}"/> to directly write to the stream. Without a custom writer both settings serialize into a
	/// pooled buffer and send it in one piece, the same bytes either way.
	/// </summary>
#else
	/// <summary>
	/// Expert option, only available in netstandard2.1+ compatible runtimes to evaluate serialization approaches
	/// </summary>
#endif
	[Obsolete("Temporary exposed expert option, used to evaluate two different approaches to serialization")]
	public bool UseReadOnlyMemory { get; set; }

	private Track _returnItemIdentity;

	/// <summary>
	/// The identity fields the <c>_bulk</c> responses report for each item, for example <c>Track.Id | Track.Index</c>, so generated ids and the
	/// concrete index behind an alias or data stream reach <c>DirectWriteAsync</c>, the response callbacks and <c>IngestAllAsync</c>.
	/// <para>Defaults to <see cref="Track.None"/>: nothing is reported. Every field makes responses larger and costs an allocation per item,
	/// and many workloads, for example logs written to a data stream, do not need them.</para>
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The value contains flags other than <see cref="Track.Id"/> and <see cref="Track.Index"/>.</exception>
	public Track ReturnItemIdentity
	{
		get => _returnItemIdentity;
		set
		{
			if ((value & ~IngestChannelStatics.AllTrack) != 0)
				throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown Track flags.");
			_returnItemIdentity = value;
		}
	}

	private string? _pipeline;

	/// <summary>
	/// The ingest pipeline every document of a <c>_bulk</c> request goes through, sent as the <c>pipeline</c> parameter.
	/// <c>"_none"</c> turns the index's default pipeline off. Defaults to <c>null</c>: nothing is sent.
	/// </summary>
	/// <exception cref="ArgumentException">The value is empty or whitespace.</exception>
	public string? Pipeline { get => _pipeline; set => _pipeline = IngestChannelStatics.ValidatePipeline(value, nameof(value)); }

	private TimeSpan? _serverTimeout;

	/// <summary>
	/// Sends <c>timeout</c> of every <c>_bulk</c> request: how long Elasticsearch waits for the active shards and for dynamic mapping updates before it gives up on an item.
	/// Defaults to <c>null</c>: nothing is sent and the server uses 1 minute.
	/// <para>This is not the client side request timeout, keep the transport request timeout longer, or the client gives up first.</para>
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The value is less than a millisecond.</exception>
	public TimeSpan? ServerTimeout
	{
		get => _serverTimeout;
		set => _serverTimeout = value is null ? null : TimeSpan.FromMilliseconds(IngestChannelStatics.ValidateServerTimeout(value, nameof(value)));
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
		set => _waitForActiveShards = IngestChannelStatics.ValidateWaitForActiveShards(value, nameof(value));
	}

	private string? _routing;

	/// <summary>
	/// Sends <c>routing</c> of every <c>_bulk</c> request: the routing value of every action that sets none of its own, see <see cref="Bulk.BulkAction.WithRouting"/>. Defaults to <c>null</c>: nothing is sent.
	/// </summary>
	/// <exception cref="ArgumentException">The value is empty.</exception>
	public string? Routing { get => _routing; set => _routing = IngestChannelStatics.ValidateRouting(value, nameof(value)); }

	/// <summary>
	/// When <c>true</c> sends <c>require_alias=true</c>: an action whose index is not an existing alias fails instead of creating an index. Defaults to <c>false</c>: nothing is sent.
	/// <see cref="Bulk.BulkAction.WithRequireAlias"/> asks for single documents.
	/// </summary>
	public bool RequireAlias { get; set; }

	/// <summary>
	/// When <c>true</c> sends <c>require_data_stream=true</c>: an action that would create a plain index because no data stream
	/// template matches fails instead. Defaults to <c>false</c>: nothing is sent. Only meaningful for channels that write to a data stream.
	/// </summary>
	public bool RequireDataStream { get; set; }

	/// <summary>
	/// Sends <c>include_source_on_error</c>: whether Elasticsearch puts a part of the document in the error of an item it could not parse.
	/// Defaults to <c>null</c>: nothing is sent and Elasticsearch decides (it includes the source).
	/// <para>The source can hold sensitive data, and the error reaches the response callbacks and your logs.</para>
	/// </summary>
	public bool? IncludeSourceOnError { get; set; }

	/// <summary>
	/// When <c>true</c> sends <c>list_executed_pipelines=true</c>: Elasticsearch lists the ingest pipelines that ran for every <c>index</c> and <c>create</c>
	/// item. They reach <see cref="Serialization.BulkResponseItem.ExecutedPipelines"/> when <see cref="ReturnItemIdentity"/> contains
	/// <see cref="Track.ExecutedPipelines"/>. Defaults to <c>false</c>: nothing is sent.
	/// </summary>
	public bool ListExecutedPipelines { get; set; }

	private IJsonTypeInfoResolver? _serializerContext;

	/// <summary> The JsonSerializerContext to use for serialization. </summary>
	[UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026:RequiresUnreferencedCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	[UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	public JsonSerializerContext SerializerContext
	{
		set
		{
			// The caller's context goes first: the reflection resolver answers for every type, so anything before it is never asked.
			_serializerContext = JsonTypeInfoResolver.Combine(
				value,
				IngestSerializationContext.Default,
				ElasticsearchTransportSerializerContext.Default,
				new DefaultJsonTypeInfoResolver()
			);
			_serializerOptions = new JsonSerializerOptions(IngestChannelStatics.SerializerOptions)
			{
				TypeInfoResolver = _serializerContext,
			};
		}
	}

	/// <summary> The JsonSerializerContexts to use for serialization. </summary>
	[UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026:RequiresUnreferencedCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	[UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	public JsonSerializerContext[] SerializerContexts
	{
		set
		{
			_serializerContext = JsonTypeInfoResolver.Combine([
				.. value,
				IngestSerializationContext.Default,
				ElasticsearchTransportSerializerContext.Default,
				new DefaultJsonTypeInfoResolver()
			]);
			_serializerOptions = new JsonSerializerOptions(IngestChannelStatics.SerializerOptions)
			{
				TypeInfoResolver = _serializerContext,
			};
		}
	}

	private JsonSerializerOptions _serializerOptions = CreateDefaultSerializerOptions();

	[UnconditionalSuppressMessage("ReflectionAnalysis", "IL2026:RequiresUnreferencedCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	[UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode", Justification = "Fallback for user TEvent types not covered by a source-generated context")]
	private static JsonSerializerOptions CreateDefaultSerializerOptions() =>
		new(IngestChannelStatics.SerializerOptions)
		{
			TypeInfoResolver = JsonTypeInfoResolver.Combine(
				new DefaultJsonTypeInfoResolver(),
				IngestSerializationContext.Default,
				ElasticsearchTransportSerializerContext.Default
			),
		};

	internal JsonSerializerOptions SerializerOptions => _serializerOptions;
}
