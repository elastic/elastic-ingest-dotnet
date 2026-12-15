// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Text.Json.Serialization.Metadata;
using Elastic.Ingest.ElasticAgent;
using Elastic.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>Registers <see cref="ElasticAgentChannel{TEvent}"/> with <see cref="IServiceCollection"/>.</summary>
/// <remarks>
/// <para>
/// The channel is a singleton that writes through the <see cref="ITransport"/> of the container, which must be set up for one node (a
/// <c>SingleNodePool</c>), for example with <c>AddElasticTransport</c> of <c>Elastic.Transport.Extensions.DependencyInjection</c>. The container creates the channel when it is first
/// resolved and, like the channel of <c>AddIngestChannel</c>, drains it when the container is disposed, for up to <see cref="IngestChannelServiceCollectionExtensions.DefaultDrainTimeout"/>.
/// </para>
/// <para>
/// What the channel does is logged to <see cref="ChannelLoggingExtensions.LoggerCategory"/> unless <c>disableLogging</c> is <c>true</c>. <b>A channel that ships the logs of
/// the application must not log through that application's logger</b>: a failing request would be logged to the logger that ships it, which sends another request. Pass
/// <c>disableLogging: true</c> for such a channel, and the same for the transport (<c>DisableLogging</c>).
/// </para>
/// </remarks>
public static class ElasticAgentChannelServiceCollectionExtensions
{
	/// <summary>Registers a channel to the HTTP endpoint input of Elastic Agent, with its options from an <see cref="IConfiguration"/> section.</summary>
	/// <remarks>
	/// The section is read when this method is called, so a wrong key or value fails at start-up. See <see cref="ElasticAgentChannelConfiguration"/> for the keys.
	/// What the arguments say wins over the file, and <paramref name="configure"/> runs last.
	/// </remarks>
	/// <param name="services">The service collection.</param>
	/// <param name="typeInfo">The metadata of <c>System.Text.Json</c> for the event, which needs no reflection.</param>
	/// <param name="configuration">The section that holds the options, for example <c>builder.Configuration.GetSection("Elastic:Agent")</c>.</param>
	/// <param name="configure">Changes the options after they are read, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the events in flight when the container is disposed. The <c>DrainTimeout</c> of the section, then the default, when left out.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does. The <c>DisableLogging</c> of the section decides when <c>false</c>.</param>
	/// <param name="allowOtherKeys"><c>true</c> when the section also holds the transport's settings, which their own reader checks.</param>
	public static IServiceCollection AddElasticAgentChannel<TEvent>(
		this IServiceCollection services,
		JsonTypeInfo<TEvent> typeInfo,
		IConfiguration configuration,
		Action<IServiceProvider, ElasticAgentChannelOptions<TEvent>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false,
		bool allowOtherKeys = false
	) where TEvent : class
	{
		_ = Guard.NotNull(services, nameof(services));
		_ = Guard.NotNull(typeInfo, nameof(typeInfo));
		_ = Guard.NotNull(configuration, nameof(configuration));
		// read once to fail now, and to know the drain and the logging before anything is resolved
		var probe = new ElasticAgentChannelOptions<TEvent>(
			new DistributedTransport(new TransportConfigurationDescriptor(new Uri("http://localhost"))),
			typeInfo
		);
		var drain = ElasticAgentChannelConfiguration.Read(configuration, probe, allowOtherKeys);
		var logging = disableLogging || IngestChannelConfiguration.Parse(configuration, true).DisableLogging == true;

		return services.AddElasticAgentChannel(
			(provider, transport) =>
			{
				var options = new ElasticAgentChannelOptions<TEvent>(transport, typeInfo);
				_ = ElasticAgentChannelConfiguration.Read(configuration, options, allowOtherKeys);
				return options;
			},
			configure,
			drainTimeout ?? drain,
			logging
		);
	}

	/// <summary>Registers a channel to the HTTP endpoint input of Elastic Agent, whose options you create.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="create">Creates the options from the services and the transport of the container.</param>
	/// <param name="configure">Changes the options after they are created, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the events in flight when the container is disposed. The default when left out, <see cref="TimeSpan.Zero"/> for no wait.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does.</param>
	public static IServiceCollection AddElasticAgentChannel<TEvent>(
		this IServiceCollection services,
		Func<IServiceProvider, ITransport, ElasticAgentChannelOptions<TEvent>> create,
		Action<IServiceProvider, ElasticAgentChannelOptions<TEvent>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false
	) where TEvent : class
	{
		_ = Guard.NotNull(services, nameof(services));
		_ = Guard.NotNull(create, nameof(create));
		_ = services.AddSingleton<ElasticAgentChannel<TEvent>>(provider =>
		{
			var options = create(provider, provider.GetRequiredService<ITransport>());
			configure?.Invoke(provider, options);
			if (!disableLogging && provider.GetService<ILoggerFactory>() is { } loggerFactory)
				options.LogWith(loggerFactory.CreateLogger($"{ChannelLoggingExtensions.LoggerCategory}.{typeof(TEvent).Name}"));
			return new DrainingElasticAgentChannel<TEvent>(options, drainTimeout ?? IngestChannelServiceCollectionExtensions.DefaultDrainTimeout);
		});
		return services;
	}
}
