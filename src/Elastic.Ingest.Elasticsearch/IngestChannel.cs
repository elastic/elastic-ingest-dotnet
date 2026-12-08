// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Channels.Diagnostics;
using Elastic.Ingest.Elasticsearch.Bulk;
using Elastic.Ingest.Elasticsearch.Serialization;
using Elastic.Ingest.Elasticsearch.Steps;
using Elastic.Ingest.Elasticsearch.Strategies;
using Elastic.Ingest.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// A composable Elasticsearch channel that delegates behavior to a single composed
/// <see cref="IIngestStrategy{TEvent}"/>. Auto-configures from <see cref="Mapping.ElasticsearchTypeContext"/>
/// when provided, or accepts an explicit strategy for full control.
/// </summary>
public class IngestChannel<TEvent> : IngestChannelBase<TEvent, IngestChannelOptions<TEvent>> where TEvent : class
{
	private readonly IIngestStrategy<TEvent> _strategy;
	private readonly string _bulkUrl;

	/// <inheritdoc cref="IngestChannel{TEvent}"/>
	public IngestChannel(IngestChannelOptions<TEvent> options) : this(options, null)
	{ }

	/// <inheritdoc cref="IngestChannel{TEvent}"/>
	public IngestChannel(IngestChannelOptions<TEvent> options, ICollection<IChannelCallbacks<TEvent, BulkResponse>>? callbackListeners) : base(
			options,
			callbackListeners
		)
	{
		_strategy = options.Strategy;
		_bulkUrl = _strategy.Target.BulkUrl;
	}

	/// <inheritdoc />
	protected override string RefreshTargets => _strategy.Target.RefreshTargets;

	/// <inheritdoc />
	protected override string BulkPathAndQuery => _bulkUrl;

	/// <inheritdoc />
	protected override BulkAction CreateBulkOperationHeader(TEvent document) =>
		_strategy.Target.CreateBulkOperationHeader(document, ChannelHash, Options.HashUpdate);

	/// <inheritdoc />
	public override async Task<bool> BootstrapElasticsearchAsync(BootstrapMethod bootstrapMethod, CancellationToken ctx = default)
	{
		if (bootstrapMethod == BootstrapMethod.None)
			return true;

		var context = new IngestContext(Options.Transport, bootstrapMethod);
		context.Set(BootstrapKeys.Inputs, CreateBootstrapInputs());
		context.Set(BootstrapKeys.IsServerless, await DetectServerlessAsync(bootstrapMethod, ctx).ConfigureAwait(false));
		var result = await StepPlanRunner.RunAsync(_strategy.Bootstrap, context, ctx).ConfigureAwait(false);
		if (context.TryGet(BootstrapKeys.ChannelHash, out var hash))
			ChannelHash = hash;
		MappingConflicts = context.TryGet(BootstrapKeys.MappingConflicts, out var conflicts) ? conflicts : Array.Empty<string>();
		// a bootstrap that succeeded is the bootstrap: the channel does not run it again before its first export
		if (result.Completed)
			BootstrapGate.ExplicitlyBootstrapped();
		return result.Completed;
	}

	/// <summary> Get the stored metadata on the index template if available </summary>
	public Task<TemplateMetadata> GetIndexTemplateMetaAsync(CancellationToken ctx = default) =>
		TemplateMetadataHelper.FetchMetaAsync(Options.Transport, _strategy.TemplateName, ctx);

	/// <summary>
	/// Applies alias management after indexing is complete.
	/// </summary>
	public async Task<bool> ApplyAliasesAsync(string indexName, CancellationToken ctx = default)
	{
		var context = new AliasContext
		{
			Transport = Options.Transport,
			IndexName = indexName,
			IndexPattern = _strategy.TemplateWildcard,
			ActiveSearchAlias = Options.TypeContext?.SearchStrategy?.ReadAlias
		};
		return await _strategy.AliasStrategy.ApplyAliasesAsync(context, ctx).ConfigureAwait(false);
	}

	/// <summary>
	/// Applies alias management after indexing is complete.
	/// </summary>
	public bool ApplyAliases(string indexName)
	{
		var context = new AliasContext
		{
			Transport = Options.Transport,
			IndexName = indexName,
			IndexPattern = _strategy.TemplateWildcard,
			ActiveSearchAlias = Options.TypeContext?.SearchStrategy?.ReadAlias
		};
		return _strategy.AliasStrategy.ApplyAliases(context);
	}

	/// <summary>
	/// The concrete index name or pattern used for refresh and alias operations.
	/// For batch-date indices (<see cref="Mapping.ElasticsearchTypeContext.IndexPatternUseBatchDate"/>),
	/// this is the fixed concrete index name (e.g., <c>my-index-2026.02.22.143055</c>).
	/// </summary>
	public string IndexName => _strategy.Target.RefreshTargets;

	/// <summary>
	/// Triggers a manual rollover of the target index or data stream.
	/// Requires the strategy to include a <see cref="IRolloverStrategy"/>.
	/// </summary>
	public async Task<bool> RolloverAsync(string? maxAge = null, string? maxSize = null, long? maxDocs = null, CancellationToken ctx = default)
	{
		if (_strategy.Rollover == null)
			throw new InvalidOperationException("RolloverStrategy is not configured.");

		var context = new RolloverContext
		{
			Transport = Options.Transport,
			Target = _strategy.Target.RefreshTargets,
			MaxAge = maxAge,
			MaxSize = maxSize,
			MaxDocs = maxDocs
		};
		return await _strategy.Rollover.RolloverAsync(context, ctx).ConfigureAwait(false);
	}

	/// <summary>
	/// Triggers a manual rollover of the target index or data stream.
	/// Requires the strategy to include a <see cref="IRolloverStrategy"/>.
	/// </summary>
	public bool Rollover(string? maxAge = null, string? maxSize = null, long? maxDocs = null)
	{
		if (_strategy.Rollover == null)
			throw new InvalidOperationException("RolloverStrategy is not configured.");

		var context = new RolloverContext
		{
			Transport = Options.Transport,
			Target = _strategy.Target.RefreshTargets,
			MaxAge = maxAge,
			MaxSize = maxSize,
			MaxDocs = maxDocs
		};
		return _strategy.Rollover.Rollover(context);
	}

	/// <summary>
	/// Fields of the index this channel writes to that have another type than its mapping wants, as found by the last bootstrap. A mapping
	/// update cannot change the type of a field, only a new index can: the channel carries on writing to the index it has, and the caller
	/// decides whether that is acceptable. Empty when there are none, or when no step compared the mappings.
	/// </summary>
	public IReadOnlyList<string> MappingConflicts { get; private set; } = Array.Empty<string>();

	private bool? _serverless;

	// Asked once per channel. A server that cannot be asked is taken for a regular one when the bootstrap is Silent, as it always was.
	private async Task<bool> DetectServerlessAsync(BootstrapMethod bootstrapMethod, CancellationToken ctx)
	{
		if (_serverless.HasValue)
			return _serverless.Value;
		try
		{
			return (_serverless = await ElasticsearchServerDetection.IsServerlessAsync(Options.Transport, ctx).ConfigureAwait(false)).Value;
		}
		catch (Exception) when (bootstrapMethod == BootstrapMethod.Silent)
		{
			return false;
		}
	}

	private BootstrapInputs CreateBootstrapInputs() =>
		new()
		{
			TemplateName = _strategy.TemplateName,
			TemplateWildcard = _strategy.TemplateWildcard,
			// Only a single concrete index can be patched; a wildcard target would touch every historical index.
			IndexName = _strategy.Target.RefreshTargets.IndexOf('*') < 0 ? _strategy.Target.RefreshTargets : null,
			GetMappingsJson = _strategy.GetMappingsJson,
			GetMappingSettings = _strategy.GetMappingSettings,
			DataStreamType = _strategy.DataStreamType,
			IndexSettings = Options.TypeContext?.IndexSettings,
			MappingVersion = Options.TypeContext?.MappingVersion,
			AiIndex = Options.TypeContext?.AiIndex ?? false,
			PatchExistingIndexOnlyWithHash = Options.PatchExistingIndexOnlyWithHash
		};
}
