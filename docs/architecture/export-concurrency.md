---
navigation_title: Export concurrency
---

# Export concurrency

A channel exports at most `ExportMaxConcurrency` buffers at a time. When several channels run in one process, as the two channels of an orchestrator do, their limits add up: the cluster sees the sum, and nothing decides which channel gets the room. `ExportConcurrencyLimiter` is that decision. It is opt in: a channel without a `SharedExportLimiter` does not touch it.

The measurements that led here are in [Where the complexity is](complexity-findings.md#export-concurrency): the right number of slots follows from the latency and the capacity of the server, not from the cores of the client.

## Using it

```csharp
var limiter = new ExportConcurrencyLimiter(total: 8);   // never more than 8 exports at once, together

var primary = new IngestChannel<Doc>(new IngestChannelOptions<Doc>(transport, ctx)
{
    BufferOptions = { SharedExportLimiter = limiter, ExportGuaranteedSlots = 2 }
});
var secondary = new IngestChannel<Doc>(new IngestChannelOptions<Doc>(transport, ctx2)
{
    BufferOptions = { SharedExportLimiter = limiter, ExportGuaranteedSlots = 2 }
});
```

The orchestrators take the same settings through `ConfigurePrimary` and `ConfigureSecondary`. The guarantees must add up to no more than the total, or the second channel throws when it is created. A guarantee is reserved even while its channel is idle, so keep the sum below the total when a channel with no guarantee must be able to run. The memory a channel can hold in flight is its slots times `OutboundBufferMaxBytes`, so the total bounds it for all channels at once.

## Rules

A **registration** is a channel's place in the limiter. It has a *guarantee* `g` and holds `h` slots. The limiter has `T` slots and `held` is the sum of the `h` of all registrations.

A registration may take a slot when:

1. `held < T`, and
2. either `h < g` (it is inside its guarantee), or `T - held > reserved`, where `reserved` is the sum over all registrations of `max(0, g - h)`: the slots that are kept free for guarantees nobody has used yet.

A registration that wants a slot it may not take yet *waits*. Whenever a slot is released or a registration is disposed, the waiting acquisitions are looked at in the order they came, and each one that may take a slot gets it.

```mermaid
stateDiagram-v2
    [*] --> Registered: Register(g), when the guarantees stay within T
    Registered --> Deregistered: Dispose
    Deregistered --> [*]
```

```mermaid
stateDiagram-v2
    [*] --> Queued: AcquireAsync, may not take a slot yet
    [*] --> Granted: AcquireAsync or TryAcquire, may take a slot
    Queued --> Granted: a slot is released and this one may take it
    Queued --> Cancelled: the token is cancelled while queued
    Queued --> Failed: the registration is disposed
    Granted --> Released: Lease.Dispose
    Cancelled --> [*]
    Failed --> [*]
    Released --> [*]
```

- A **Granted** acquisition holds one slot until its lease is disposed. Disposing twice gives the slot back once.
- A cancellation that arrives after the grant does not take the slot back: the caller has the lease.
- Disposing a registration returns its unused guarantee to the pool at once and fails its queued acquisitions. Leases it holds stay valid, and `held` goes down as they are disposed.

### Invariants

1. `held` is never more than `T`, and `held` is the sum of what the registrations hold.
2. The guarantees of the registrations together are never more than `T`.
3. A registration that holds less than its guarantee waits only while every slot is held (`held == T`), and then it gets the next slot that is released, before any registration that is borrowing. It is never made to wait for a slot that is free. It can wait for one that was borrowed before it registered, because a guarantee is kept free from the moment of registration on, not taken back from a slot that is already in use.
4. Nothing waits that could take a slot: after every operation, no queued acquisition is allowed to take one.
5. Every acquisition ends in one of Released, Cancelled or Failed: when all leases are disposed and all registrations are disposed, `held` is `0` and the queue is empty.
6. A guarantee is kept whether or not its registration uses it, so progress depends on the guarantees: when they add up to less than `T`, every registration can always get a slot sooner or later, because at least one slot is nobody's. When they add up to `T`, a registration with a guarantee of `0` waits for as long as the others are registered, even if they are idle. Leave a slot unreserved for channels that should always be able to run, and dispose a channel that is done.
7. The operations are linearizable: any concurrent run gives a state that some one-at-a-time order of the same operations gives.

## In the channel

`ExportBufferAsync` takes a slot before its first attempt and gives it back in its `finally`, so every way an export ends gives the slot back: success, an exhausted retry budget, an exception, cancellation and dispose. The slot is held across the backoff waits of the retries, because the export is still in flight. A wait for a slot that is cancelled leaves its items unattempted, which ends them as *abandoned* (see [Channel lifecycle](channel-lifecycle.md)).

The channel's own `ExportMaxConcurrency` still applies first; the slot is the second gate. An export that waits for a slot counts in `exports.inflight`, because it is started.

The registration is made when the channel is created and ends with `Dispose`, which returns the guarantee.
