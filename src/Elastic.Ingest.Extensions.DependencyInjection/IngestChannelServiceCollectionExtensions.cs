// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Ingest.Elasticsearch;
using Elastic.Mapping;
using Elastic.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elastic.Ingest.Extensions.DependencyInjection;

/// <summary>Registers <see cref="IngestChannel{TEvent}"/> with <see cref="IServiceCollection"/>.</summary>
/// <remarks>
/// <para>
/// Each registration adds a singleton <see cref="IngestChannel{TEvent}"/> that writes through the <see cref="ITransport"/> of the container, the one
/// <c>AddElasticTransport</c> of <c>Elastic.Transport.Extensions.DependencyInjection</c> registers. The container creates the channel when it is first resolved
/// and disposes it when the container is disposed.
/// </para>
/// <para>
/// A channel that is disposed loses the documents it had not exported, so the channel of the container drains first: it waits up to
/// <see cref="DefaultDrainTimeout"/> (or the <c>drainTimeout</c> you pass) for what it accepted. Set <c>ItemsAbandonedCallback</c> on the options to hear
/// how many documents were still in flight after that. Resolve the channel in your own code and call <c>WaitForDrainAsync</c> before shutdown when you
/// cannot afford the wait on the thread that disposes the container.
/// </para>
/// <para>
/// What the channel does is logged to <see cref="ChannelLoggingExtensions.LoggerCategory"/>, a dot and the name of the document type, when the container has an
/// <see cref="ILoggerFactory"/>, unless <c>disableLogging</c> is <c>true</c>. The logging is added after <c>configure</c> ran, so the callbacks you set there
/// still run.
/// </para>
/// </remarks>
public static class IngestChannelServiceCollectionExtensions
{
	/// <summary>How long the channel of the container waits at disposal for the documents it accepted: 30 seconds.</summary>
	public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);

	/// <summary>Registers a channel that writes <typeparamref name="TDocument"/> as its mapping context says.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="typeContext">The mapping context of the document, for example <c>MyContext.Product.Context</c>.</param>
	/// <param name="configure">Changes the options before the channel is created, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the documents in flight when the container is disposed. <see cref="DefaultDrainTimeout"/> when left out, <see cref="TimeSpan.Zero"/> for no wait.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does.</param>
	public static IServiceCollection AddIngestChannel<TDocument>(
		this IServiceCollection services,
		ElasticsearchTypeContext typeContext,
		Action<IServiceProvider, IngestChannelOptions<TDocument>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false
	) where TDocument : class
	{
		_ = Guard.NotNull(typeContext, nameof(typeContext));
		return AddIngestChannel(
			services,
			(_, transport) => new IngestChannelOptions<TDocument>(transport, typeContext),
			configure,
			drainTimeout,
			disableLogging
		);
	}

	/// <summary>Registers a channel whose options you create, for a strategy or a mapping context of your own.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="create">Creates the options from the services and the transport of the container.</param>
	/// <param name="configure">Changes the options after they are created, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the documents in flight when the container is disposed. <see cref="DefaultDrainTimeout"/> when left out, <see cref="TimeSpan.Zero"/> for no wait.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does.</param>
	public static IServiceCollection AddIngestChannel<TDocument>(
		this IServiceCollection services,
		Func<IServiceProvider, ITransport, IngestChannelOptions<TDocument>> create,
		Action<IServiceProvider, IngestChannelOptions<TDocument>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false
	) where TDocument : class
	{
		_ = Guard.NotNull(services, nameof(services));
		_ = Guard.NotNull(create, nameof(create));
		_ = services.AddSingleton<IngestChannel<TDocument>>(
			provider => Build(provider, provider.GetRequiredService<ITransport>(), create, configure, drainTimeout, disableLogging)
		);
		return services;
	}

	/// <summary>
	/// Registers a channel under a key, for an application that writes to more than one cluster or more than one way. The channel uses the transport
	/// registered under the same key (<c>AddKeyedElasticTransport</c>). Resolve it with <c>[FromKeyedServices]</c>.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="serviceKey">The key of the channel and of the transport it uses.</param>
	/// <param name="typeContext">The mapping context of the document, for example <c>MyContext.Product.Context</c>.</param>
	/// <param name="configure">Changes the options before the channel is created, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the documents in flight when the container is disposed. <see cref="DefaultDrainTimeout"/> when left out, <see cref="TimeSpan.Zero"/> for no wait.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does.</param>
	public static IServiceCollection AddKeyedIngestChannel<TDocument>(
		this IServiceCollection services,
		object serviceKey,
		ElasticsearchTypeContext typeContext,
		Action<IServiceProvider, IngestChannelOptions<TDocument>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false
	) where TDocument : class
	{
		_ = Guard.NotNull(typeContext, nameof(typeContext));
		return AddKeyedIngestChannel(
			services,
			serviceKey,
			(_, transport) => new IngestChannelOptions<TDocument>(transport, typeContext),
			configure,
			drainTimeout,
			disableLogging
		);
	}

	/// <summary>Registers a channel under a key, with options that you create from the services and the transport registered under the same key.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="serviceKey">The key of the channel and of the transport it uses.</param>
	/// <param name="create">Creates the options from the services and the keyed transport.</param>
	/// <param name="configure">Changes the options after they are created, with access to the services. Optional.</param>
	/// <param name="drainTimeout">How long to wait for the documents in flight when the container is disposed. <see cref="DefaultDrainTimeout"/> when left out, <see cref="TimeSpan.Zero"/> for no wait.</param>
	/// <param name="disableLogging"><c>true</c> to not log what the channel does.</param>
	public static IServiceCollection AddKeyedIngestChannel<TDocument>(
		this IServiceCollection services,
		object serviceKey,
		Func<IServiceProvider, ITransport, IngestChannelOptions<TDocument>> create,
		Action<IServiceProvider, IngestChannelOptions<TDocument>>? configure = null,
		TimeSpan? drainTimeout = null,
		bool disableLogging = false
	) where TDocument : class
	{
		_ = Guard.NotNull(services, nameof(services));
		_ = Guard.NotNull(serviceKey, nameof(serviceKey));
		_ = Guard.NotNull(create, nameof(create));
		_ = services.AddKeyedSingleton<IngestChannel<TDocument>>(
			serviceKey,
			(provider, key) => Build(provider, provider.GetRequiredKeyedService<ITransport>(key), create, configure, drainTimeout, disableLogging)
		);
		return services;
	}

	private static IngestChannel<TDocument> Build<TDocument>(
		IServiceProvider provider,
		ITransport transport,
		Func<IServiceProvider, ITransport, IngestChannelOptions<TDocument>> create,
		Action<IServiceProvider, IngestChannelOptions<TDocument>>? configure,
		TimeSpan? drainTimeout,
		bool disableLogging
	) where TDocument : class
	{
		var options = create(provider, transport);
		configure?.Invoke(provider, options);
		if (!disableLogging && provider.GetService<ILoggerFactory>() is { } loggerFactory)
			options.LogWith(loggerFactory);
		return new DrainingIngestChannel<TDocument>(options, drainTimeout ?? DefaultDrainTimeout);
	}
}
