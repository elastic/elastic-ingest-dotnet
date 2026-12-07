// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Mapping;
using Elastic.Transport;

namespace Elastic.Ingest.Elasticsearch;

/// <summary>
/// The ready-made workflows that keep a primary and a secondary index in step, by name. Each returns an <see cref="ISyncOrchestrator{TEvent}"/>:
/// start it, write to it, and complete it. A workflow is a run, and a new run needs a new one.
/// </summary>
public static class IngestWorkflows
{
	/// <summary>
	/// Every run sends the whole data set: what a run did not send is removed from both indices when it completes
	/// (<see cref="IncrementalSyncOrchestrator{TEvent}"/>).
	/// </summary>
	public static ISyncOrchestrator<TEvent> IncrementalSync<TEvent>(
		ITransport transport,
		ElasticsearchTypeContext primary,
		ElasticsearchTypeContext secondary
	) where TEvent : class => new IncrementalSyncOrchestrator<TEvent>(transport, primary, secondary);

	/// <summary>
	/// Every run sends the documents that changed: nothing is removed when it completes (<see cref="DeltaSyncOrchestrator{TEvent}"/>).
	/// A run that rolled an index over backfills it first, through <see cref="DeltaSyncOrchestrator{TEvent}.BackfillRolledOverIndicesAsync"/>.
	/// </summary>
	public static ISyncOrchestrator<TEvent> DeltaSync<TEvent>(
		ITransport transport,
		ElasticsearchTypeContext primary,
		ElasticsearchTypeContext secondary
	) where TEvent : class => new DeltaSyncOrchestrator<TEvent>(transport, primary, secondary);
}
