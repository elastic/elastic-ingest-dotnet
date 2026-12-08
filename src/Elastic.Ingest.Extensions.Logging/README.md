# Elastic.Ingest.Extensions.Logging

Connects the channels of [`Elastic.Channels`](https://www.nuget.org/packages/Elastic.Channels), [`Elastic.Ingest.Transport`](https://www.nuget.org/packages/Elastic.Ingest.Transport) and [`Elastic.Ingest.Elasticsearch`](https://www.nuget.org/packages/Elastic.Ingest.Elasticsearch) to `Microsoft.Extensions.Logging`.

The channels work on their own threads and report through callbacks. This package sets those callbacks for you, so a failed export, a retry, a rejected document and a lost one reach your `ILogger` with fixed event ids and structured fields.

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context);
options.UseLogger(loggerFactory, describeRejection: item => $"{item.Status} {item.Error?.Reason}");

using var channel = new IngestChannel<Product>(options);
```

- Callbacks you set before `UseLogger` still run, after the log line. Set the ones you want to keep before the call.
- Nothing the logger throws reaches the threads of the channel.
- The events, their levels and their fields are in `ChannelLogEvents` and in the [documentation](https://elastic.github.io/elastic-ingest-dotnet/channels/logging-and-diagnostics/).
- The only dependency besides `Elastic.Channels` is `Microsoft.Extensions.Logging.Abstractions`. The messages are source generated, and the package is marked AOT compatible on `net8.0+` (it has no reflection; CI does not publish it with `PublishAot`).

## Documentation

Full documentation: **<https://elastic.github.io/elastic-ingest-dotnet/>**
