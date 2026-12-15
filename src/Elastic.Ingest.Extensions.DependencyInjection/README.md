# Elastic.Ingest.Extensions.DependencyInjection

Registers [`Elastic.Ingest.Elasticsearch`](https://www.nuget.org/packages/Elastic.Ingest.Elasticsearch) channels with `Microsoft.Extensions.DependencyInjection`, and connects channels to `Microsoft.Extensions.Logging`. It mirrors [`Elastic.Transport.Extensions.DependencyInjection`](https://www.nuget.org/packages/Elastic.Transport.Extensions.DependencyInjection), which registers the transport a channel writes through.

```csharp
builder.Services.AddElasticTransport(builder.Configuration.GetSection("Elastic"));
builder.Services.AddIngestChannel<Product>(MyContext.Product.Context);
```

- A singleton `IngestChannel<T>` built on the `ITransport` of the container, created when it is first resolved.
- Buffer options, drain timeout and logging from an `IConfiguration` section, read by hand without reflection (trimming and native AOT friendly): `AddIngestChannel(typeContext, section)`. An unknown key or a value that does not parse is an error.
- `AddElasticAgentChannel`: an `ElasticAgentChannel<T>` (from [`Elastic.Ingest.ElasticAgent`](https://www.nuget.org/packages/Elastic.Ingest.ElasticAgent)) for the HTTP endpoint input of Elastic Agent, with its options from a configuration section, drained at disposal.
- Keyed channels for several clusters: `AddKeyedIngestChannel`, using the transport registered under the same key.
- Logs to the `ILoggerFactory` of the container in the category `Elastic.Ingest` and the document type, unless you pass `disableLogging`.
- **Disposing the container drains the channel first**, for up to 30 seconds (`drainTimeout`), because disposing a channel is not a flush. Documents still in flight after that are reported to `ItemsAbandonedCallback`.

Without the container, `options.LogWith(loggerFactory)` connects any channel to `ILogger` in one call, with fixed event ids (`ChannelLoggingExtensions`, from `1001`), so it can be used next to the `LogWith` of `Elastic.Transport` (ids `1` to `3`, category `Elastic.Transport`):

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
options.LogWith(loggerFactory);
```

- Callbacks you set before `LogWith` still run, after the log line. Set the ones you want to keep before the call.
- Nothing the logger throws reaches the threads of the channel.
- The messages are source generated, and the package is marked AOT compatible on `net8.0+` (it has no reflection; CI does not publish it with `PublishAot`).
- `Elastic.Channels` itself has no dependency on `Microsoft.Extensions.Logging` or the container: this package is where they meet.

## Documentation

Full documentation: **<https://elastic.github.io/elastic-ingest-dotnet/>**

- [Dependency injection](https://elastic.github.io/elastic-ingest-dotnet/channels/dependency-injection/): registration, keys and the drain at disposal
- [Logging and diagnostics](https://elastic.github.io/elastic-ingest-dotnet/channels/logging-and-diagnostics/): the log events and how to use them with the transport's
