---
navigation_title: Metrics
---

# Metrics

A channel can publish OpenTelemetry compatible metrics through `System.Diagnostics.Metrics`. They are off by default, so a channel that does not ask for them does no extra work.

```csharp
var options = new IngestChannelOptions<Order>(transport)
{
    EnableMetrics = true,
    MetricsName = "orders",                                   // the value of the `channel` tag, defaults to the channel's type name
    MetricsTags = { new("deployment", "blue") }               // extra tags on every measurement
};
using var channel = new IngestChannel<Order>(options);
```

Listen with the OpenTelemetry SDK, `dotnet-counters`, or a `MeterListener`:

```csharp
services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Elastic.Channels"));
```

```text
dotnet-counters monitor --counters Elastic.Channels
```

## Instruments

| Instrument | Kind | Unit | What it tells you |
|---|---|---|---|
| `elastic.channels.items.published` | counter | `{item}` | items accepted into the channel |
| `elastic.channels.items.publish.failed` | counter | `{item}` | writes the channel did not accept, for example after it was completed |
| `elastic.channels.items.ended` | counter | `{item}` | items that are done, tagged `end`: `exported`, `exhausted`, `dropped` or `abandoned` |
| `elastic.channels.items.retried` | counter | `{item}` | items sent again after a retryable result |
| `elastic.channels.items.pending` | gauge | `{item}` | items accepted and not done yet: the backlog |
| `elastic.channels.exports` | counter | `{export}` | calls to the export, tagged `outcome`: `response` or `exception` |
| `elastic.channels.exports.inflight` | gauge | `{export}` | exports running now |
| `elastic.channels.exports.target` | gauge | `{export}` | exports that may run at once now; below `MaxConcurrency` while adaptive concurrency holds the channel back |
| `elastic.channels.exports.target.changes` | counter | `{change}` | times adaptive concurrency moved that number, tagged `direction`: `decrease` or `increase` |
| `elastic.channels.exports.slots.held` | gauge | `{slot}` | slots of the shared export limiter this channel holds (only with a `SharedExportLimiter`) |
| `elastic.channels.export.items` | histogram | `{item}` | items in each export |
| `elastic.channels.export.duration` | histogram | `s` | how long each export took |
| `elastic.channels.buffer.duration` | histogram | `s` | how long a buffer waited from its first item to its flush |
| `elastic.channels.writes.blocked` | counter | `{write}` | writes that had to wait because the channel was full |

## Reading them

- **The backlog is growing** when `items.pending` keeps rising. `writes.blocked` rising with it means producers are waiting on the channel: exports are the bottleneck.
- **Nothing is lost silently** when `items.ended{end="exhausted"}` and `items.ended{end="dropped"}` stay at zero. An exhausted item used up its retries, a dropped one was evicted by a full channel set to drop.
- **The server is pushing back** when `exports.target` drops below `MaxConcurrency` and `exports.target.changes{direction="decrease"}` rises. The target climbs back by one for every ten clean exports (`increase`), so a target that stays low means exports keep asking for retries. Chart `exports.target` next to `exports.inflight`: inflight cannot pass the target.
- **Channels are competing for slots** when `exports.slots.held` of several channels adds up to the limiter's total while `items.pending` grows.
- **Retries** show as `items.retried` and as `exports` with more calls than buffers.
- **Latency** is `buffer.duration` (waiting to be sent, set by `OutboundBufferMaxLifetime` and the batch size) plus `export.duration` (sending).

`items.ended{end="abandoned"}` counts items whose export stopped because the channel was cancelled. Items that were still queued at that moment are in neither `ended` nor lost: they stay in `items.pending`.

The meter is disposed with the channel, so a measurement taken after `Dispose` is dropped. The design and the invariants these metrics keep are in [Channel lifecycle](../architecture/channel-lifecycle.md).
