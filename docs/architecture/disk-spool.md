---
navigation_title: Disk spool
---

# Disk spool

A channel keeps its events in memory, so a crash, or an Elasticsearch outage that outlasts the retries, loses them. A disk spool is the outbox that closes that gap: a batch is written to disk before it is exported, removed once every record in it reached an end, and picked up again after a restart. It is the design behind [#399](https://github.com/elastic/elastic-ingest-dotnet/issues/399), a channel option that every shipper built on `IngestChannelBase` gets, such as the Serilog sink, the NLog target and the Microsoft.Extensions.Logging provider in ecs-dotnet.

:::{note}
**Status: the seam, the Elasticsearch records and the first disk spool are implemented.** `IngestChannelBase` writes each event once as the bulk operation it sends, sends stored records as they are and maps the response to a result per record. `Elastic.Channels.DiskSpooling` has the segment format, recovery, the two-slot checkpoint, rollover and cleanup, the hard `MaxBytes` with its three full modes, the reader circuit, the shared disk budget and `RecordEnded`, all over `IFileSystem` and tested against a fault injecting file system. It also keeps a dead letter queue under `dlq/` (itself a spool, part of `MaxBytes`, dropping its oldest letters when full) for rejected, out-of-retries and evicted records, written and synced before the batch ends. The hot cache keeps a just appended batch in memory (`HotCacheMaxBytes`), so it is leased without a read and with its events. A segment records where its records go (the bulk path and query), so a backlog is sent where it was written for. Pipes connect it to other pipelines: `AppendFromAsync` cuts a `PipeReader` into records and appends them, and `CreateReader` gives the records as a `PipeReader` that ends a batch when the consumer advanced past it. Not yet there: memory mapped files. The spool reads its options from configuration, syncs inside the `FsyncInterval`, expires batches by `MaxAge` and publishes its metrics as the `Elastic.Channels.DiskSpooling` meter. Each step checks the code against the state machines at the end of this page.
:::

## Decisions

| Question | Decision |
|---|---|
| When is an event safe on disk? | When the inbound loop flushes a batch: one append, one write call. `TryWrite` does not change. A crash loses at most what is still in memory, bounded by `OutboundBufferMaxLifetime` and the inbound buffer. |
| What is on disk? | The wire records: the NDJSON bulk operations as they are sent. An event is serialized once, and the bytes are the request body, from the memory they were written from or from a file read or mapped view on replay. |
| Where does it live? | A new package, `Elastic.Channels.DiskSpooling`, which depends on `Elastic.Channels` only. The wire codec for Elasticsearch is in `Elastic.Ingest.Elasticsearch`, implemented once in `IngestChannelBase`. |
| What happens to a record that keeps failing? | Retries do not keep records on disk. A record that is rejected, or runs out of `ExportMaxRetries`, leaves the spool, into the dead letter queue when there is one. |
| What happens during an outage? | The reader stops leasing batches and the backlog stays on disk. See [the reader circuit](#the-reader-circuit). |

## How a batch travels

```text
TryWrite -> inbound channel -> inbound loop --- serialize the batch once --> spool.Append (one write)
                                                                                |
            hot cache: the same bytes and the events, until exported <----------+
                                                                                |
            reader: next frame after the read cursor -> outbound channel -> export of records
                    (hot cache hit: the same bytes; otherwise a read, or a slice of a mapped view)

an export ends -> per record: acknowledged | rejected | out of retries
               -> dead letter written and synced first -> commit cursor -> checkpoint -> segment deleted
```

`BufferOptions.Spool` is the seam. It is an `IChannelSpool` in `Elastic.Channels`, and the channel needs three things from its subclass: write an event as a record, export a batch of records, and say per record what the response meant (done, retry, reject). `IngestChannelBase` has all three. A channel that is given a spool and cannot do that fails at construction, it never ignores the option.

## On disk

One directory per channel. A second process that opens it gets an exception, not a corrupted spool.

```text
<dir>/.lock                 held for the life of the spool
<dir>/checkpoint            two slots, written alternately
<dir>/segments/<seq>.seg    the segments, in order
<dir>/dlq/                  the dead letter queue: its own checkpoint and segments
<dir>/quarantine/           segments that cannot be read, kept for someone to look at
```

A segment starts with a 64 byte header: a magic number, the format version, the sequence number, the creation time, the length and checksum of the target, and a checksum of the header. The target follows the header (at most 2 KiB): the text the records are sent to, for Elasticsearch the bulk path and query they were written under. A batch for another target starts a segment of its own, and a lease gives the target back as `RecordBatch.Target`, so a backlog that waited across a restart, or across a change of configuration, goes where it was meant to go. After it come frames, one per batch:

```text
[frame length][record count][first record time][xxh3 checksum][end offset of each record][the NDJSON of the batch]
```

The batch is contiguous, so a replayed frame is one slice, and that slice is the request body. A frame is also the unit of group commit, of torn write detection (a frame whose checksum does not match is not a frame) and of checkpointing. The end offsets let a subset of the records be sent again after a partial failure without copying a byte: the retry body is the same memory in several slices.

### Storage

| Backend | Where | How |
|---|---|---|
| File | every target, the default | One write per frame. A replay is one read into a pooled buffer. |
| Memory mapped | .NET 8 and later, optional | Segments are preallocated, never sparse: writing through a mapping onto a full disk is a fatal signal on Linux. The inbound loop serializes straight into the mapped view, a replay hands a slice of the view to the export with no read, and a segment is unmapped before it is deleted, which Windows needs. |

All file access of the File backend goes through `System.IO.Abstractions` (`IFileSystem`), as it does in docs-builder. `DiskSpoolOptions.FileSystem` defaults to the real file system. The memory mapped backend needs a path the operating system can map, so it accepts the real file system only and throws at construction for any other. The pipes of the spool are created over the streams the file system gives (`IFileStream` is a `Stream`).

### Testing against a file system

The spool is tested on `MockFileSystem` from `System.IO.Abstractions.TestingHelpers`, wrapped by a fault injecting file system that adds what a mock does not have: a sync point per file, a quota, and a crash. A crash cuts every file back to its last sync, optionally tearing the frame in flight or flipping bits in it. A fault is an operation that throws at a chosen call or byte: `IOException` for a full volume, `UnauthorizedAccessException`, a file that disappears, a rename that does not happen. The cases are:

- the layout is created, and a second spool on the same directory fails on the lock;
- a torn tail, a torn header, a corrupt checkpoint slot and a corrupt frame in a sealed segment each recover as [described](#recovery);
- a segment is deleted only after the checkpoint file was written and synced, whatever fails in between;
- a full volume while appending, while rolling over, while writing the checkpoint and while writing the dead letter queue;
- a directory that is read only, missing or removed while the spool runs;
- a leftover segment before the checkpoint, a segment with an unknown version, and a file in the directory that is not ours.

Each case is a property over generated operations and generated faults, and the requirements of [the specifications](#specifications) are checked after every operation.

## Cursors

A position is a segment sequence number and an offset, and positions are ordered. Four cursors describe where a spool is:

| Cursor | Kept | Means |
|---|---|---|
| head | memory, rebuilt by scanning the tail | the end of the last appended frame |
| read | memory | the next frame to lease to an export |
| commit | memory | every frame before it reached an end |
| checkpoint | the `checkpoint` file | the commit cursor, made durable |

They are ordered: checkpoint ≤ commit ≤ read ≤ head. Several exports run at once and end in any order, so the commit cursor moves over the contiguous run of frames that ended, and a frame that ended early waits for the ones before it. A frame that was rejected or ran out of retries is dead lettered, and synced, before the commit cursor passes it.

The checkpoint is written to the older of two slots, each with a generation number and a checksum. Recovery takes the valid slot with the highest generation, so a write torn by a crash costs one checkpoint and not both, and no rename is needed. It is written at most once per `CheckpointInterval` (one second by default, on the channel's `TimeProvider`), when a segment is sealed and when the spool is closed.

## Rollover and cleanup

A segment is sealed when the next frame would pass `SegmentMaxBytes` (64 MiB by default) or the segment is older than `SegmentMaxAge`. The next segment is opened, and for the memory mapped backend preallocated, before the active one fills, so a roll over is not a pause. A sealed segment is deleted only once the checkpoint **on disk** is past its end: persist first, delete second. A crash in between leaves a segment that recovery deletes.

## Bounds

`MaxBytes` is the most the spool takes on disk, and it is a hard limit: it covers every file in the directory, the segments, the checkpoint and the dead letter queue. A segment counts at the size it is allocated with (the full `SegmentMaxBytes` for a preallocated or memory mapped one), and a new segment is opened only when it fits, so the directory never grows past `MaxBytes`, not even by one segment. The options are checked when the spool is created: `MaxBytes` must hold at least two segments, so that one can be written while the other is read. `DeadLetterMaxBytes` is the share of `MaxBytes` the dead letter queue may use (a tenth by default), and the segments get the rest. `MinFreeDiskBytes` adds a floor on the free space of the volume: a spool whose volume has less free space than that is full, whatever it has used. `MaxAge` bounds the age of what is kept: a batch that is older than that when it is its turn to be exported is not sent. It ends as expired, with its records dead lettered when `DeadLetterOn` has `Expired`; when the letters cannot be written the batch stays and is looked at again after a second. Age is that of the append, kept in the frame, so it survives a restart. It is checked when the reader looks at the next batch. While the circuit is open the reader waits, and that wait ends when the next batch would expire, so an outage does not keep old batches on disk; that is the only timer `MaxAge` arms, and a spool with nothing pending arms none.

### A budget shared with other spools

Several spools, or other holders, can share the disk through one `GuaranteedBudget` (`DiskSpoolOptions.Budget`, `BudgetGuarantee`, `BudgetWeight`). One unit is one segment file: a segment takes a unit when it is created and gives it back when it is deleted, so the budget bounds the number of segments across the spools, next to the `MaxBytes` of each. A spool without a unit does what `FullMode` says:

- `Wait`: the append waits for a unit (it asks the budget, and keeps the unit it is granted for its next segment). A spool in this mode is never asked to give segments back.
- `DropNewest`: the batch is not durable.
- `DropOldest`: the spool evicts its own oldest segment first. When the spool is inside its guarantee and still has no unit it waits for one, and other spools in `DropOldest` mode that borrowed beyond their guarantee are asked to give units back. The one that is asked evicts its oldest closed segment, its records are dead lettered as evicted when that is on, and it never evicts a segment that has a batch in flight.

Segments found by recovery take units when there are free ones: they are on disk whatever the budget says. Those that find none are counted as `UnbudgetedSegments`, and take units, before any new segment does, at the next append or when a segment is deleted. The budget calls the give back handler while other spools hold their locks, so the handler only schedules the eviction on the pool.

When a bound is reached, `FullMode` says what happens, and it is a transition of [the spool machine](#the-spool): `Wait` holds the inbound loop, so the inbound channel fills and `BoundedChannelFullMode` applies; `DropOldest` evicts the oldest sealed segment and counts its records; `DropNewest` exports the batch from memory only and counts it as not durable. A write error such as a full volume is treated as a full spool, and never throws into the application. The used bytes, the limit and the free space are metrics, so a spool that nears its limit shows before it is full.

## Durability

| `SpoolDurability` | Survives |
|---|---|
| `OsBuffered` | a crash of the process |
| `FsyncPerBatch` | a power loss, at the cost of a sync per batch |
| `FsyncInterval` (default, one second) | a power loss, except for the last interval |

The loss window with the default is the events still in memory (at most `OutboundBufferMaxLifetime` of them, and what is in the inbound buffer), plus the last sync interval after a power loss. It is documented, and counted by a metric. A graceful `Dispose` appends what is in the inbound buffer without exporting it and writes a final checkpoint.

## Recovery

On start the spool takes the lock and reads the checkpoint, deletes the segments before it, quarantines those it cannot read, and scans from the checkpoint verifying each frame. In the tail segment it truncates at the first torn frame. In a sealed segment a corrupt frame is skipped, reported and counted. Recovery run twice gives the result of running it once. While it runs, writes wait in the inbound channel. A channel that finds a backlog starts its loops at construction instead of with the first write, which changes [the lifecycle of a channel](channel-lifecycle.md) for channels with a spool. A drain asked for while recovery runs waits for it, so a channel that is completed right after construction still exports what the last run left.

## Delivery

Delivery is **at least once**. A record that was acknowledged after the last checkpoint is sent again after a crash, so the duplicates are bounded by the checkpoint interval. For documents with an `_id` and a `create` action a duplicate is rejected as a conflict, and for a data stream a duplicate is a document that appears twice. The dead letter queue is at least once as well: a frame that was dead lettered and not checkpointed before a crash is sent, and dead lettered, again.

## The dead letter queue

A record that left the spool without being delivered is appended to the dead letter queue, in the same segment format under `dlq/`, with a trailer: the reason (rejected, out of retries, expired, evicted, corrupt), the item status, the error the server gave, the number of attempts and the original position. `DeadLetterOn` chooses the reasons, and rejected and out of retries are the default. The queue has its own bounds and its own cursor.

- `ReadAsync` returns the letters, with the header and source bytes.
- `ReplayAsync` appends the letters a predicate chooses back to the spool, as wire records, for another try after the cause was fixed.
- `AcknowledgeAsync` moves the cursor of the queue, which is what lets its segments be deleted.

Records that leave without a dead letter queue go to a callback that names the reason. The callbacks that exist, such as `ServerRejectionCallback` and `ExportMaxRetriesCallback`, still get the events while the batch is in the hot cache.

## Pipes

`DiskSpool.AppendFromAsync(PipeReader, RecordSplitter, ...)` is the input of a pipeline that has a pipe: a request body, a socket. A `RecordSplitter` says how long the first record in the bytes read so far is, so the spool never parses a record. Each record is copied once, into a pooled batch, and a batch is appended when it is full and before the read waits for more bytes, so the bytes read are as durable as `Durability` says before the connection is idle. With the full mode `Wait` the call waits, the reader is not advanced, and the sender is slowed down through its pipe. The caller owns the reader, and a record has to fit its buffer.

`DiskSpool.CreateReader()` is the output: a `PipeReader` over the leased batches, one after the other, whose buffer is the memory of the batches as it is. `AdvanceTo` is the commit: a batch ends, with every record done, when the consumer advanced past its last byte, and not before. `Complete` releases the batches that were not advanced past, and an exception makes it a failed request for the circuit. It needs `LeaseAsync` to be able to wait or not, so there are two variants of the one lease routine and nothing else about leasing changed. The reader and a channel on the same spool would take each other's batches, so a spool has one of them.

## The reader circuit

A request that failed as a whole, with no response or a 429 or a 5xx for the request, says nothing about the records in it, so it never ends them: they are released and stay on disk, whatever the retries said. If the reader kept leasing batches during an outage, each would run its retries and move the backlog into the dead letter queue. So after `CircuitThreshold` such failures in a row the reader stops leasing and the backlog stays on disk. Batches in flight finish their retries, and only they can be dead lettered. After a backoff, one probe batch is leased with a single attempt. When it succeeds the circuit closes and the backoff starts over. When it fails its frame is released, not ended, so it stays on disk, and the circuit opens again with a longer backoff. While the circuit is open `MaxBytes` and `MaxAge` still bound the disk.

## Specifications

Each machine below is a CsCheck specification in `tests/Elastic.Channels.Tests/Spool`, in the style of [the other state machines](state-machines.md): a transition system, requirements that must hold on every reachable state, a proof of that over the whole state space, and deliberate faults that the requirements must catch by name. A loop in a diagram is an action that does nothing in that state. The implementation has not been written, so there is no conformance check yet: it comes with the code, and drives the real spool along every transition of these proofs.

### The segment

Two segments are proved, which is what a roll over needs: only one is written to, they open in order, the oldest sealed one is evicted first, the checkpoint on disk passes a segment only when it is not written to any more, and bytes are cut only from the tail of the segment that was written to when the process went away. The diagram is one segment, which is what fits in a drawing.

<!-- spec:spool-segment -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Open"| n1;
  n0["Absent"];
  n1 -->|"Seal"| n2;
  n1 -->|"Recover"| n3;
  n1["Active"];
  n2 -->|"Persist"| n4;
  n2 -->|"Evict"| n5;
  n2 -->|"Quarantine"| n6;
  n2["Sealed"];
  n3 -->|"Persist"| n7;
  n3 -->|"Evict"| n8;
  n3 -->|"Quarantine"| n9;
  n3["Sealed+cut"];
  n4 -->|"Delete, Recover"| n10;
  n4 -->|"Evict"| n11;
  n4["Sealed/past"];
  n5 -->|"Persist"| n11;
  n5["Evicted"];
  n6 -->|"Persist"| n12;
  n6["Quarantined"];
  n7 -->|"Delete, Recover"| n13;
  n7 -->|"Evict"| n14;
  n7["Sealed+cut/past"];
  n8 -->|"Persist"| n14;
  n8["Evicted+cut"];
  n9 -->|"Persist"| n15;
  n9["Quarantined+cut"];
  n10["Deleted/past"];
  class n10 terminal;
  n11["Evicted/past"];
  class n11 terminal;
  n12["Quarantined/past"];
  class n12 terminal;
  n13["Deleted+cut/past"];
  class n13 terminal;
  n14["Evicted+cut/past"];
  class n14 terminal;
  n15["Quarantined+cut/past"];
  class n15 terminal;
  info["states: 16<br/>transitions: 19<br/>depth: 4<br/>terminal: 6<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:spool-segment -->

### The frame

A batch from the moment it is on disk. `Persist` is the checkpoint on disk and `DeadLetter` the dead letter on disk. A crash returns a frame that the checkpoint did not pass to appended, which is why a frame can be dead lettered twice.

<!-- spec:spool-frame -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Lease"| n1;
  n0 -->|"Expire"| n2;
  n0 -->|"Evict"| n3;
  n0 -->|"Ack, Reject, Exhaust, DeadLetter, Commit, Persist"| n0;
  n0 -->|"Crash"| n4;
  n0["Appended"];
  n1 -->|"Lease, Expire, Evict, DeadLetter, Commit, Persist"| n1;
  n1 -->|"Ack"| n5;
  n1 -->|"Reject"| n6;
  n1 -->|"Exhaust"| n7;
  n1 -->|"Crash"| n4;
  n1["Leased"];
  n2 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n2;
  n2 -->|"Commit"| n8;
  n2 -->|"Crash"| n4;
  n2["Expired"];
  n3 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n3;
  n3 -->|"Commit"| n8;
  n3 -->|"Crash"| n9;
  n3["Evicted"];
  n4 -->|"Lease"| n1;
  n4 -->|"Expire"| n2;
  n4 -->|"Evict"| n3;
  n4 -->|"Ack, Reject, Exhaust, DeadLetter, Commit, Persist, Crash"| n4;
  n4["Appended/crashed"];
  n5 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n5;
  n5 -->|"Commit"| n8;
  n5 -->|"Crash"| n4;
  n5["Acked"];
  n6 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, Commit, Persist"| n6;
  n6 -->|"DeadLetter"| n10;
  n6 -->|"Crash"| n4;
  n6["Rejected"];
  n7 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, Commit, Persist"| n7;
  n7 -->|"DeadLetter"| n11;
  n7 -->|"Crash"| n4;
  n7["Exhausted"];
  n8 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit"| n8;
  n8 -->|"Persist"| n12;
  n8 -->|"Crash"| n4;
  n8["Committed"];
  n9 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist, Crash"| n9;
  n9 -->|"Commit"| n8;
  n9["Evicted/crashed"];
  n10 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n10;
  n10 -->|"Commit"| n13;
  n10 -->|"Crash"| n14;
  n10["Rejected+dlq"];
  n11 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n11;
  n11 -->|"Commit"| n13;
  n11 -->|"Crash"| n14;
  n11["Exhausted+dlq"];
  n12 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit, Persist"| n12;
  n12 -->|"Crash"| n15;
  n12["Committed/checkpointed"];
  n13 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit"| n13;
  n13 -->|"Persist"| n16;
  n13 -->|"Crash"| n14;
  n13["Committed+dlq"];
  n14 -->|"Lease"| n17;
  n14 -->|"Expire"| n18;
  n14 -->|"Evict"| n19;
  n14 -->|"Ack, Reject, Exhaust, DeadLetter, Commit, Persist, Crash"| n14;
  n14["Appended+dlq/crashed"];
  n15 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit, Persist, Crash"| n15;
  n15["Committed/checkpointed/crashed"];
  n16 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit, Persist"| n16;
  n16 -->|"Crash"| n20;
  n16["Committed+dlq/checkpointed"];
  n17 -->|"Lease, Expire, Evict, DeadLetter, Commit, Persist"| n17;
  n17 -->|"Ack"| n21;
  n17 -->|"Reject"| n10;
  n17 -->|"Exhaust"| n11;
  n17 -->|"Crash"| n14;
  n17["Leased+dlq"];
  n18 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n18;
  n18 -->|"Commit"| n13;
  n18 -->|"Crash"| n14;
  n18["Expired+dlq"];
  n19 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n19;
  n19 -->|"Commit"| n13;
  n19 -->|"Crash"| n22;
  n19["Evicted+dlq"];
  n20 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Commit, Persist, Crash"| n20;
  n20["Committed+dlq/checkpointed/crashed"];
  n21 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist"| n21;
  n21 -->|"Commit"| n13;
  n21 -->|"Crash"| n14;
  n21["Acked+dlq"];
  n22 -->|"Lease, Expire, Evict, Ack, Reject, Exhaust, DeadLetter, Persist, Crash"| n22;
  n22 -->|"Commit"| n13;
  n22["Evicted+dlq/crashed"];
  info["states: 23<br/>transitions: 230<br/>depth: 6<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:spool-frame -->

### The cursors

Two frames, so that exports can end out of order, and the four cursors. The requirements are: the cursors stay ordered, they describe the frames (every frame before the commit cursor ended), none moves back except the read and commit cursors in a crash, a lease takes the next frame, and the commit cursor never passes a frame that is leased. After a crash the next frame to lease is the first one the checkpoint did not pass. The machine has too many states to draw, the proof is its documentation.

### The spool

A spool recovers before it opens, falls back to memory when it hits an IO error and does not recover by itself, and writes its final checkpoint before it closes. The diagram is the `Wait` mode. `DropOldest` and `DropNewest` differ in one thing, what a batch is told at a full spool, and all three modes are proved.

<!-- spec:spool-phase -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Start"| n1;
  n0 -->|"Recovered, RecoveryFails, DiskFull, Room, IoError, Close, Flush, Closed"| n0;
  n0 -->|"Append"| n2;
  n0["Created"];
  n1 -->|"Start, DiskFull, Room, IoError, Flush, Closed"| n1;
  n1 -->|"Recovered"| n3;
  n1 -->|"RecoveryFails"| n4;
  n1 -->|"Append"| n5;
  n1 -->|"Close"| n6;
  n1["Recovering"];
  n2 -->|"Start"| n1;
  n2 -->|"Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Close, Flush, Closed"| n2;
  n2["Created/Waits"];
  n3 -->|"Start, Recovered, RecoveryFails, Room, Flush, Closed"| n3;
  n3 -->|"DiskFull"| n7;
  n3 -->|"IoError"| n4;
  n3 -->|"Append"| n8;
  n3 -->|"Close"| n9;
  n3["Open"];
  n4 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Flush, Closed"| n4;
  n4 -->|"Append"| n10;
  n4 -->|"Close"| n6;
  n4["Faulted"];
  n5 -->|"Start, DiskFull, Room, IoError, Append, Flush, Closed"| n5;
  n5 -->|"Recovered"| n3;
  n5 -->|"RecoveryFails"| n4;
  n5 -->|"Close"| n6;
  n5["Recovering/Waits"];
  n6 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Close, Flush, Closed"| n6;
  n6 -->|"Append"| n11;
  n6["Closed"];
  n7 -->|"Start, Recovered, RecoveryFails, DiskFull, Flush, Closed"| n7;
  n7 -->|"Room"| n3;
  n7 -->|"IoError"| n4;
  n7 -->|"Append"| n12;
  n7 -->|"Close"| n9;
  n7["Full"];
  n8 -->|"Start, Recovered, RecoveryFails, Room, Append, Flush, Closed"| n8;
  n8 -->|"DiskFull"| n7;
  n8 -->|"IoError"| n4;
  n8 -->|"Close"| n9;
  n8["Open/Persisted"];
  n9 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Close, Closed"| n9;
  n9 -->|"Append"| n13;
  n9 -->|"Flush"| n14;
  n9["Closing"];
  n10 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Flush, Closed"| n10;
  n10 -->|"Close"| n6;
  n10["Faulted/NotDurable"];
  n11 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Close, Flush, Closed"| n11;
  n11["Closed/Refused"];
  n12 -->|"Start, Recovered, RecoveryFails, DiskFull, Append, Flush, Closed"| n12;
  n12 -->|"Room"| n3;
  n12 -->|"IoError"| n4;
  n12 -->|"Close"| n9;
  n12["Full/Waits"];
  n13 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Close, Closed"| n13;
  n13 -->|"Flush"| n14;
  n13["Closing/Refused"];
  n14 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Close, Flush"| n14;
  n14 -->|"Append"| n15;
  n14 -->|"Closed"| n16;
  n14["Closing/flushed"];
  n15 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Close, Flush"| n15;
  n15 -->|"Closed"| n16;
  n15["Closing/flushed/Refused"];
  n16 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Close, Flush, Closed"| n16;
  n16 -->|"Append"| n17;
  n16["Closed/flushed"];
  n17 -->|"Start, Recovered, RecoveryFails, DiskFull, Room, IoError, Append, Close, Flush, Closed"| n17;
  n17["Closed/flushed/Refused"];
  info["states: 18<br/>transitions: 180<br/>depth: 6<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:spool-phase -->

### The circuit

The state of the reader circuit alone. The requirements that involve batches in flight, the probe and the dead letter queue are proved in the full machine, which is too large to draw.

<!-- spec:spool-circuit -->
```mermaid
flowchart LR
  classDef initial stroke:#495057,stroke-width:2px,stroke-dasharray: 3 3;
  classDef terminal stroke:#0b7285,stroke-width:4px;
  classDef deadlock stroke:#c92a2a,stroke-width:4px;
  classDef truncated stroke:#f08c00,stroke-width:4px,stroke-dasharray: 5 5;
  classDef note stroke:#868e96,stroke-dasharray: 3 3;
  start((start));
  start --> n0;
  class start initial;
  n0 -->|"Trip"| n1;
  n0["Closed, backoff 0"];
  n1 -->|"BackoffElapsed"| n2;
  n1["Open, backoff 0"];
  n2 -->|"ProbeSucceeds"| n0;
  n2 -->|"ProbeFails"| n3;
  n2["HalfOpen, backoff 0"];
  n3 -->|"BackoffElapsed"| n4;
  n3["Open, backoff 1"];
  n4 -->|"ProbeSucceeds"| n0;
  n4 -->|"ProbeFails"| n5;
  n4["HalfOpen, backoff 1"];
  n5 -->|"BackoffElapsed"| n6;
  n5["Open, backoff 2"];
  n6 -->|"ProbeSucceeds"| n0;
  n6 -->|"ProbeFails"| n5;
  n6["HalfOpen, backoff 2"];
  info["states: 7<br/>transitions: 10<br/>depth: 6<br/>terminal: 0<br/>deadlock: 0"];
  class info note;
  subgraph legend["Legend"]
    legendTerminal["terminal"];
    legendDeadlock["deadlock"];
    legendTruncated["truncated"];
  end
  class legendTerminal terminal;
  class legendDeadlock deadlock;
  class legendTruncated truncated;
```
<!-- /spec:spool-circuit -->

## What is not a machine

- **The probe has one attempt.** It is a choice, and the spec makes it explicit: a probe that retried would run for seconds while the circuit is half open.
- **The fsync timer.** With `FsyncInterval` a write that comes inside the interval is not synced at once, so a timer on the `TimeProvider` is armed for the rest of the interval, and only while something is unsynced. It fires once, syncs the active segment and is gone: an idle spool has no timer, and a spool that keeps writing syncs on the append that passes the interval and arms none. Without the timer the last writes before a quiet period would wait for the next append to become durable.
- **Fsync is not in the models.** `FsyncInterval` is a loss window and not a state: the property tests drop the unsynced suffix of the in-memory backend at any point and check that what is left is a prefix of what was appended.
- **Expiry at the segment level is eviction by age.** One transition with two triggers, `Evict`, so it is not a machine of its own. A frame older than `MaxAge` is expired when it reaches the read cursor.
