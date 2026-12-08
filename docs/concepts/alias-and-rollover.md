---
navigation_title: Alias and rollover
---

# Alias and rollover services

The alias service manages Elasticsearch aliases after indexing is complete. They enable zero-downtime index swapping and search routing.

## IAliasStrategy

```csharp
public interface IAliasStrategy
{
    Task<bool> ApplyAliasesAsync(AliasContext context, CancellationToken ctx = default);
    bool ApplyAliases(AliasContext context);
}
```

## Built-in implementations

### NoAliasStrategy

No-op. Does not create or modify any aliases. This is the default for data streams and wired streams.

### LatestAndSearchAliasStrategy

Creates two aliases:
1. A **latest alias** pointing to the most recently created index
2. A **search alias** pointing to all indices matching the pattern

This enables a pattern where:
- Writers always target the latest index
- Readers search across all indices via the search alias
- Index rotation is transparent to consumers

Auto-selected when the type context has both a `ReadAlias` (from `SearchStrategy`) and a `WriteTarget` (from `IndexStrategy`).

## Rollover


Rollover strategies control manual rollover of indices or data streams. Rollover creates a new backing index when conditions are met.

### IRolloverStrategy

```csharp
public interface IRolloverStrategy
{
    Task<bool> RolloverAsync(RolloverContext context, CancellationToken ctx = default);
    bool Rollover(RolloverContext context);
}
```

### Built-in services

#### NoRolloverStrategy

No-op. Always returns `true` without performing any rollover.

#### ManualRolloverStrategy

Calls `POST {target}/_rollover` with optional conditions. To use it, compose a full `IngestStrategy<T>` that includes the rollover strategy:

```csharp
var strategy = new IngestStrategy<LogEntry>(
    LoggingContext.LogEntry.Context,
    BootstrapPlans.DataStream(),
    IngestTarget.ForDataStream<LogEntry>("logs-myapp-production", "_bulk"),
    new NoAliasStrategy(),
    new ManualRolloverStrategy()
);
var options = new IngestChannelOptions<LogEntry>(transport, strategy,
    LoggingContext.LogEntry.Context);
using var channel = new IngestChannel<LogEntry>(options);

// Rollover with conditions
await channel.RolloverAsync(maxAge: "7d", maxSize: "50gb");

// Rollover with max document count
await channel.RolloverAsync(maxDocs: 10_000_000);

// Unconditional rollover
await channel.RolloverAsync();
```

### Rollover conditions

| Condition | Description |
|-----------|-------------|
| `maxAge` | Maximum age of the index (e.g. "7d", "30d") |
| `maxSize` | Maximum primary shard size (e.g. "50gb") |
| `maxDocs` | Maximum number of documents |

When no conditions are specified, rollover is unconditional.

### When to use

Manual rollover is useful when:
- ILM is not available (e.g. self-managed clusters without ILM)
- You need programmatic control over when rollover happens
- You want to trigger rollover based on application-level events
