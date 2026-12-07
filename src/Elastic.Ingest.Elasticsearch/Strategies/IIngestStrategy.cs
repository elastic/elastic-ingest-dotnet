// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Ingest.Elasticsearch.Steps;

namespace Elastic.Ingest.Elasticsearch.Strategies;

/// <summary>
/// Composed strategy that defines all behaviors for an <see cref="IngestChannel{TEvent}"/>.
/// Use <see cref="IngestStrategies"/> factory methods to create common configurations,
/// or implement directly for full control.
/// </summary>
public interface IIngestStrategy<TEvent> where TEvent : class
{
	/// <summary> The plan of steps that creates the index and component templates, run by the channel's bootstrap. </summary>
	StepPlan Bootstrap { get; }

	/// <summary> Where documents go: the bulk operation header, the bulk URL and the names to refresh. </summary>
	IngestTarget<TEvent> Target { get; }

	/// <summary> Alias strategy controlling alias management after indexing. </summary>
	IAliasStrategy AliasStrategy { get; }

	/// <summary> Optional rollover strategy for manually rolling over indices or data streams. </summary>
	IRolloverStrategy? Rollover { get; }

	/// <summary> The index template name for bootstrap. </summary>
	string TemplateName { get; }

	/// <summary> The index template wildcard pattern for bootstrap. </summary>
	string TemplateWildcard { get; }

	/// <summary> Function to get mappings JSON for bootstrap component templates. </summary>
	Func<string>? GetMappingsJson { get; }

	/// <summary> Function to get settings that accompany mappings (analysis settings, etc.). </summary>
	Func<string>? GetMappingSettings { get; }

	/// <summary> Data stream type (e.g. "logs", "metrics") for inferring built-in component templates. </summary>
	string? DataStreamType { get; }
}
