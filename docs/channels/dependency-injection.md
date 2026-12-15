---
navigation_title: Dependency injection
---

# Dependency injection

`Elastic.Ingest.Extensions.DependencyInjection` registers an `IngestChannel<T>` with `Microsoft.Extensions.DependencyInjection`. The channel is a singleton that writes through the `ITransport` of the container, logs to the `ILoggerFactory` of the container, and is drained when the container is disposed.

```shell
dotnet add package Elastic.Ingest.Extensions.DependencyInjection
```

It follows the shape of [`Elastic.Transport.Extensions.DependencyInjection`](https://elastic.github.io/elastic-transport-net/usage/dependency-injection/), which registers the transport the channel writes through.

## Register a channel

```csharp
builder.Services.AddElasticTransport(builder.Configuration.GetSection("Elastic")); // <1>
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context); // <2>
```

1. The transport comes from `Elastic.Transport.Extensions.DependencyInjection`. Any registration of `ITransport` works.
2. Nothing else is needed. The channel creates its templates and index itself, once, before its first export: see [bootstrap](#bootstrap).

Take the channel where you need it:

```csharp
public class ProductWriter(IngestChannel<Product> channel)
{
    public bool Write(Product product) => channel.TryWrite(product);
}
```

The container creates the channel when it is first resolved. `configure` runs after the options are created and has the services, so it can read configuration, an `ILogger` or other registrations. To build the options yourself, for a target or a strategy of your own, pass a function:

```csharp
builder.Services.AddIngestChannel<Product>((provider, transport) =>
    new IngestChannelOptions<Product>(transport,
        IngestStrategy.Index<Product>(MyContext.Product.Context, BootstrapPlans.IndexWithIlm("my-policy")),
        MyContext.Product.Context));
```

## Read the channel options from configuration

Pass a configuration section to take the buffer options, the drain timeout and the logging switch from a file:

```csharp
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context, builder.Configuration.GetSection("Elastic:Product"));
```

```json
{
  "Elastic": {
    "Product": {
      "InboundBufferMaxSize": 50000,
      "OutboundBufferMaxSize": 500,
      "OutboundBufferMaxLifetime": "00:00:10",
      "ExportMaxConcurrency": 2,
      "ExportMaxRetries": 5,
      "BoundedChannelFullMode": "DropOldest",
      "DrainTimeout": "00:00:15"
    }
  }
}
```

| Key | Type |
|---|---|
| `InboundBufferMaxSize`, `OutboundBufferMaxSize`, `ExportMaxConcurrency`, `ExportGuaranteedSlots`, `ExportMaxRetries` | Whole number |
| `OutboundBufferMaxBytes` (not on `netstandard2.0`) | Whole number of bytes |
| `OutboundBufferMaxLifetime`, `DrainTimeout` | Time span, such as `00:00:10` |
| `BoundedChannelFullMode` | `Wait`, `DropNewest`, `DropOldest` or `DropWrite` |
| `DisableLogging` | `true` to not log what the channel does |

A key that is absent keeps its default. A key the channel does not know, or a value that does not parse, throws when `AddIngestChannel` is called, so a misspelled `ExportMaxRetrys` fails at start-up and does not pass in silence. Like the transport's reader, this one reads the keys by hand, without the reflection of the configuration binder, so it works in a trimmed or native AOT application. What you pass in code wins over the file (`drainTimeout`, and `disableLogging: true`), and `configure` runs last.

To keep the channel options in the same section as the transport settings, let the transport accept the keys of the channel and let the channel reader leave the transport's keys to it. Each reader then rejects what neither of them knows:

```csharp
var section = builder.Configuration.GetSection("Elastic");
builder.Services.AddElasticTransport(_ => section.ToTransportConfiguration(IngestChannelConfiguration.Keys)); // <1>
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context, section, allowOtherKeys: true); // <2>
```

1. `ToTransportConfiguration` needs `Elastic.Transport.Extensions.DependencyInjection` 2.1.0 or later. `IngestChannelConfiguration.Keys` lists the keys of this page.
2. `allowOtherKeys: true` is for a section that also holds the transport's settings. Without it, any key that is not in the table is an error.

`IngestChannelConfiguration.ReadBufferOptions(section, options)` is the same reader for a channel you create yourself. It returns the `DrainTimeout` of the section.

## Send to an Elastic Agent

`AddElasticAgentChannel` registers an [`ElasticAgentChannel<TEvent>`](elastic-agent.md), which sends to the HTTP endpoint input of Elastic Agent. It writes through the `ITransport` of the container, which must have one node: `Uri` in the transport's section gives a `SingleNodePool`. The options come from a section, and the channel comes from the `Elastic.Ingest.ElasticAgent` package, which this package references, and drains when the container is disposed, like the channel above.

```csharp
var section = builder.Configuration.GetSection("Elastic");
builder.Services.AddElasticTransport(_ => section.ToTransportConfiguration(ElasticAgentChannelConfiguration.Keys));
builder.Services.AddElasticAgentChannel(MyJsonContext.Default.LogLine, section, allowOtherKeys: true);
```

```json
{
  "Elastic": {
    "Uri": "http://agent:8080",
    "Path": "/ingest",
    "SecretHeader": "X-Secret",
    "WaitForCompletionTimeout": "00:00:30",
    "Compress": true,
    "ExportMaxRetries": 5,
    "DrainTimeout": "00:00:15"
  }
}
```

The keys are those of [`IngestChannelConfiguration`](#read-the-channel-options-from-configuration) and the options of the agent channel: `Path`, `Method` (`POST` or `PUT`), `WaitForCompletionTimeout` (a time span, `00:00:00` for none), `Compress`, `SecretHeader`, `SecretValue`, `HmacHeader`, `HmacKey`, `HmacAlgorithm` (`Sha256` or `Sha1`) and `HmacPrefix`. An unknown key or a value that does not parse throws when the channel is registered. Keep `SecretValue` and `HmacKey` out of the file, as [the transport's documentation](https://elastic.github.io/elastic-transport-net/usage/dependency-injection/#keep-api-keys-out-of-the-file) says for an API key: they are plain keys of the section, so an environment variable `Elastic__SecretValue` or a user secret supplies them.

:::{warning}
A channel that ships the logs of the application must not log through the logger that it ships: a failing request would be logged, which sends another request. Pass `disableLogging: true` (or `"DisableLogging": true`), and set `DisableLogging` on the transport too.
:::

## Several channels, several clusters

`AddKeyedIngestChannel` registers a channel under a key. It uses the transport registered under the same key (`AddKeyedElasticTransport`), so one application can write to two clusters:

```csharp
builder.Services.AddKeyedElasticTransport("logs", builder.Configuration.GetSection("Elastic:Logs"));
builder.Services.AddKeyedElasticTransport("products", builder.Configuration.GetSection("Elastic:Products"));

builder.Services.AddKeyedIngestChannel<LogLine>("logs", MyContext.LogLine.Context);
builder.Services.AddKeyedIngestChannel<Product>("products", MyContext.Product.Context);

public class ProductWriter([FromKeyedServices("products")] IngestChannel<Product> channel) { /* ... */ }
```

## Bootstrap

A registered channel keeps the default of every channel: `BootstrapMethod.Failure`. Resolving it does not touch the cluster and does not block; the first export bootstraps the templates and index once, and the documents written meanwhile buffer. `AddIngestChannel` adds nothing to this and changes none of it. See [bootstrap](composable-channel.md#bootstrap) for the three methods.

To fail fast, so that a wrong credential or an unreachable cluster stops the application at startup, bootstrap yourself once the host has built:

```csharp
var app = builder.Build();
var channel = app.Services.GetRequiredService<IngestChannel<Product>>();
await channel.BootstrapElasticsearchAsync(BootstrapMethod.Failure); // throws when a step fails
await app.RunAsync();
```

When the templates are managed elsewhere (Terraform, a deployment job, a key without manage rights), turn the bootstrap off in `configure`:

```csharp
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context, (_, options) =>
{
    options.BootstrapMethod = BootstrapMethod.None;
});
```

## Logging

The channel logs what it exports, retries, rejects and loses to a logger of the `ILoggerFactory` of the container, in the category `Elastic.Ingest`, a dot and the document type. Pass `disableLogging: true` to turn it off, for example when you wire the callbacks yourself. The events are in [logging and diagnostics](logging-and-diagnostics.md#log-events), and the logging is added after `configure` ran, so the callbacks you set there still run.

## Disposal drains the channel

Disposing a channel is not a flush: documents it accepted and had not exported are lost. The container disposes the channel at shutdown, so the channel of the container drains first. It waits up to `IngestChannelServiceCollectionExtensions.DefaultDrainTimeout` (30 seconds), or the `drainTimeout` you pass, for the documents it accepted to reach an end:

```csharp
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context, (_, options) =>
{
    options.ItemsAbandonedCallback = count => /* documents still in flight after the wait */;
}, drainTimeout: TimeSpan.FromSeconds(10));
```

- What is still in flight after the wait is reported to `ItemsAbandonedCallback`, and logged as `ItemsAbandoned` when logging is on.
- `drainTimeout: TimeSpan.Zero` disables the wait: the channel is disposed as it is.
- The wait blocks the thread that disposes the container, as `Dispose` of a channel does. A host that disposes on a thread you cannot afford to block should call `await channel.WaitForDrainAsync(...)` itself on shutdown, for example from `IHostApplicationLifetime.ApplicationStopping`, before the container is disposed. Drain once: it also completes the channel, so it accepts no more documents afterwards.

## Next

[Logging and diagnostics](logging-and-diagnostics.md) lists the log events, and shows how to use the logging of the channel and of the transport together.
