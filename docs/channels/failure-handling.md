---
navigation_title: Failure handling
---

# Failure handling

`TryWrite` returns before anything reaches the cluster, so a failure never comes back to the line that wrote the document. It comes back through callbacks you set on the channel options. This page says what the channel retries, what it gives up on, and how you find out.

## What happens to a document

Every document the channel accepts ends in exactly one way:

| Outcome | What it means | Where you hear about it |
|---------|---------------|-------------------------|
| **Exported** | The cluster stored it (2xx) | `ExportResponseCallback` sees every response |
| **Retried, then exported** | A retryable failure, a later attempt worked | `ExportRetryCallback` before each retry |
| **Exhausted** | Still retryable after `ExportMaxRetries` retries, or the export threw | `ExportMaxRetriesCallback` with the documents |
| **Rejected** | The cluster refused it for good (a 400, say) | `ServerRejectionCallback` with each document and its response item |
| **Dropped** | The inbound buffer was full in `DropWrite` mode | `BufferItemDropped` |
| **Abandoned** | The channel was disposed or cancelled before it was done | `ItemsAbandonedCallback` with a count |

## What is retried

For an Elasticsearch `_bulk` request:

- **A whole request** answered with `429` or `503` is sent again in full. Both say the request was not processed, so nothing is indexed twice. A `502` or `504` could mean a gateway passed the request on, so the documents are reported through `ExportMaxRetriesCallback` and not sent again.
- **A single item** that failed with `429`, `502`, `503` or `504` is retried alone. Items that succeeded are not sent again.
- **Any other non-2xx status** on an item rejects that document.
- **An HTTP failure of the whole request** that is not one of those (a 401, a 500) is not retried. The channel calls `ExportExceptionCallback` and `ExportMaxRetriesCallback`.
- **An exception** thrown by the export is not retried unless you say so with `BufferOptions.ExportRetryOnException`. The default is never: repeating a failure that does not change helps no one, and for documents without an id a request that did reach the server could be indexed twice.

The number of retries is `ExportMaxRetries` (default 3). The wait before retry `n` (counting from 0) is `ExportBackoffPeriod(n)`, by default `2 * (n + 1)` seconds, so 2s, 4s, 6s.

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    BufferOptions =
    {
        ExportMaxRetries = 5,
        ExportBackoffPeriod = attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
        ExportRetryOnException = e => e is HttpRequestException
    }
};
```

A batch that waits for its backoff gives its export slot back, so it does not hold up the other batches. See [buffering and backpressure](buffering-and-backpressure.md).

## Listening

```csharp
var options = new IngestChannelOptions<Product>(transport, MyContext.Product.Context)
{
    ExportExceptionCallback = e => logger.LogError(e, "export failed"),
    ExportRetryCallback = docs => logger.LogWarning("retrying {Count} documents", docs.Count),
    ExportMaxRetriesCallback = docs => deadLetter.Add(docs),
    ServerRejectionCallback = rejected =>
    {
        foreach (var (doc, item) in rejected)
            logger.LogError("rejected {Status}: {Error}", item.Status, item.Error?.Reason);
    },
    ItemsAbandonedCallback = count => logger.LogError("{Count} documents were lost on dispose", count)
};
```

The callbacks run on the channel's own threads. Keep them quick, and do not throw from them. With the `Elastic.Ingest.Extensions.DependencyInjection` package, `options.LogWith(...)` sets all of them for you. The full list is in `IChannelCallbacks`; [logging and diagnostics](logging-and-diagnostics.md) shows the rest.

To listen from more than one place, pass listeners to the constructor: `new IngestChannel<Product>(options, listeners)`. Their callbacks are combined with the ones on the options.

## Drain before you dispose

```csharp
var drained = await channel.WaitForDrainAsync(TimeSpan.FromSeconds(30), ctx);
```

`WaitForDrainAsync` completes the channel: the inbound side is closed, so `TryWrite` and `WaitToWriteAsync` return `false` from then on, and the call waits until every accepted document has reached an end from the table above. It returns:

- `true` when the channel drained.
- `false` when `maxWait` passed first, or the channel was disposed while it waited.

Without `maxWait` the wait is an estimate from the number of pending batches, the request timeout of the transport and the backoff of the retries, so an export that never finishes does not hold you for ever.

`Dispose` is **not a flush**. It waits up to one backoff period (the second value of `ExportBackoffPeriod`, 4 seconds by default) for running exports, on the calling thread, then ends the channel. Documents that had not reached an end are lost, and `ItemsAbandonedCallback` is called once with how many. It is not called when nothing was lost. Drain first, and treat `false` from the drain as a reason to look at the callbacks.

## What a workflow's `CompleteAsync` returns

A [workflow](../concepts/workflows.md) drains its channels for you in `CompleteAsync`, and adds the steps that move aliases and remove what a run did not send. It returns:

- `true` when everything finished. The run is final: a second `CompleteAsync` throws `InvalidOperationException`.
- `false`, with nothing changed, when a channel did not drain within `drainMaxWait`. You can call it again.

A step that fails, such as a reindex or a delete-by-query that ends with failures, a refresh or an alias switch that the cluster refuses, throws. A completion that fails after its first change to the cluster leaves the run `Interrupted`: writes are refused, and the next `CompleteAsync` resumes at the first step that did not finish. See [workflows](../concepts/workflows.md).

## Bootstrap failures

The channel bootstraps itself before its first export, without blocking the constructor. With `BootstrapMethod.Failure`, the default, a failed bootstrap rejects the documents of the export that asked for it, through the callbacks above, and the next export tries again. `BootstrapMethod.Silent` carries on and exports anyway, and `None` never bootstraps. `BootstrapElasticsearchAsync(BootstrapMethod.Failure)` at startup throws when a step fails instead, and when it succeeds the channel skips its own bootstrap. A cluster that answers 401 or 403 puts the way out in the message: set `BootstrapMethod.None` when the credentials may write but not manage templates. See [bootstrap](composable-channel.md#bootstrap).

## Next

[Logging and diagnostics](logging-and-diagnostics.md) shows how to wire the callbacks to your logger and read the channel's state.
