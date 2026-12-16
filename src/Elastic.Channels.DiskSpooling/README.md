# Elastic.Channels.DiskSpooling

A durable disk spool for [`Elastic.Channels`](https://www.nuget.org/packages/Elastic.Channels). A channel keeps its events in memory: a crash, or an Elasticsearch outage that outlasts the retries, loses them. With a spool, a batch is written to disk before it is exported, leaves the disk when every record of it reached an end, and is sent again after a restart.

```shell
dotnet add package Elastic.Channels.DiskSpooling
```

The package targets `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0` and `net11.0`.

## Switch it on

The spool is one option of the buffer. It works for every channel that supports records, which is every channel that derives from `IngestChannelBase` in `Elastic.Ingest.Elasticsearch`. A channel that does not support records throws at construction when it is given a spool: the option is never ignored.

```csharp
using Elastic.Channels;
using Elastic.Channels.DiskSpooling;

var options = new IngestChannelOptions<LogEvent>(transport, mapping)
{
    BufferOptions = new BufferOptions
    {
        Spool = new DiskSpool(new DiskSpoolOptions
        {
            Directory = "/var/lib/myapp/spool/logs",
            MaxBytes = 2L * 1024 * 1024 * 1024
        })
    }
};
using var channel = new IngestChannel<LogEvent>(options);
```

One directory belongs to one channel in one process. A second spool on the same directory throws.

## What happens when

| Situation | What the spool does | What you see |
|---|---|---|
| The process crashes or is killed | A restart reads the checkpoint, cuts off a torn last frame and exports everything after the checkpoint, in the order it was written. | Duplicates: about one `CheckpointInterval` of batches, plus what was in flight. |
| The machine loses power | With `FsyncInterval` (default) a batch is on disk after at most one interval; `FsyncPerBatch` syncs every batch. | At most the last `FsyncInterval` of appended batches is gone. |
| Elasticsearch is down | After `CircuitThreshold` failed requests in a row it stops leasing. The backlog waits on disk, and one probe batch goes out each `CircuitBackoff`. | `circuit.state` is `1`; the disk fills towards `MaxBytes`. |
| The directory reaches `MaxBytes` | `FullMode` decides: `Wait` pushes back on the channel, `DropNewest` exports from memory only, `DropOldest` evicts the oldest idle segment. | `records.not_durable` or `records.ended{outcome=evicted}` count up. |
| The server rejects a document | The record ends as rejected and goes to the dead letter queue; the rest of the batch goes on. | `ServerRejectionCallback`, and a letter to read with `DeadLetters.ReadAsync`. |
| A record runs out of retries | It ends as exhausted, and goes to the dead letter queue. | `ExportMaxRetriesCallback`, and a letter. |
| You change the pipeline or the data stream | A backlog is sent to the bulk path and query it was written under, new events to the new one. | Two targets in flight for a while. |
| A batch is older than `MaxAge` | It is not sent: it ends as expired. | `records.ended{outcome=expired}`. |
| A file is damaged | A frame that fails its checksum is skipped and counted; a segment that cannot be read moves to `quarantine/`. | `batches.corrupt`, `Statistics.QuarantinedSegments`. |
| A second process uses the directory | It throws `InvalidOperationException` when it recovers. | One directory belongs to one spool. |

## What it guarantees

- **Durable at the batch.** The channel appends one batch per flush, in one write. `TryWrite` is unchanged and returns at once. A crash loses the events that were still in memory: at most one `OutboundBufferMaxLifetime` of events and what the inbound buffer holds.
- **At least once.** After a restart the spool starts at its checkpoint. Records that ended after the last checkpoint, which is written at most once per `CheckpointInterval`, are sent again. Use an `_id` with `create`, or a data stream where a duplicate is harmless.
- **Sent as they were written.** Each event is serialized once, to the bulk operation that goes on the wire, and a replayed batch is sent from those bytes without serializing again.
- **Bounded.** `MaxBytes` is a hard limit on the whole directory. When it is reached `FullMode` decides: `Wait` pushes back on the channel, `DropNewest` exports the batch from memory only, `DropOldest` evicts the oldest segments that nobody is exporting.
- **Nothing is lost silently.** A record the server refuses, or one that ran out of retries, ends: it is counted, handed to `DiskSpoolOptions.RecordEnded`, and kept in the dead letter queue (`DeadLetterOn`, default rejected and exhausted; evicted can be added). The letter is synced before the batch ends, so after a crash it can be there twice, not zero times. `spool.DeadLetters.ReadAsync`, `ReplayAsync` (puts records back in the spool) and `AcknowledgeAsync` work it. The queue is part of `MaxBytes` (`DeadLetterMaxBytes`, default a tenth) and drops its oldest letters, counted, when full.
- **An outage is not a loss.** After `CircuitThreshold` failed requests in a row the spool stops leasing, and the backlog waits on disk. It lets one batch through, with one attempt, when `CircuitBackoff` has passed, and closes when that one is delivered.

## When it is on disk, and after a restart

| `Durability` | A batch survives | Cost of an append (200 KB batch) |
|---|---|---|
| `OsBuffered` | a crash of the process | 35 µs |
| `FsyncInterval` (default) | a crash of the machine, except the last `FsyncInterval` (1 s): a write inside the interval is synced by a timer when it ends, and an idle spool arms none | 137 µs |
| `FsyncPerBatch` | a crash of the machine | 3.5 ms |

The checkpoint, the place a restart begins, is two slots in `checkpoint`, written at most once per `CheckpointInterval` (1 s) and on rollover, flush and dispose, and synced unless the mode is `OsBuffered`. A torn or damaged slot falls back to the other, which means more records are sent again, not fewer. A segment is deleted only after the checkpoint on disk has passed it.

**After a restart nothing has to be done.** The channel recovers the spool when it is built: the directory is locked, the checkpoint is read, a torn last frame is cut off, a frame that fails its checksum is skipped and counted, and a segment that cannot be read is moved to `quarantine/`. A channel that finds a backlog starts exporting it at once, without a write, in the order it was written. What was acknowledged after the last checkpoint is sent again: at most about one `CheckpointInterval` of batches, plus what was in flight.

Not covered: the spool syncs files, not directories, because .NET has no portable way to. After a power loss a segment created or deleted just before may be missing from, or still in, the directory; the first costs a batch that was never acknowledged, the second a segment that recovery deletes.

A second spool on the same directory, in this process or another, throws `InvalidOperationException` when it recovers (a channel does that when it is built): the directory is locked, one directory belongs to one spool. Give each channel its own.

## Options

| Option | Default | |
|---|---|---|
| `SegmentMaxBytes` | 64 MiB | A batch is never split, so a larger one gets a segment of its own. |
| `MaxBytes` | 2 GiB | At least twice `SegmentMaxBytes`. |
| `FullMode` | `Wait` | `Wait`, `DropNewest`, `DropOldest`. |
| `Durability` | `FsyncInterval` | `OsBuffered` survives a crash of the process; `FsyncPerBatch` and `FsyncInterval` also a crash of the machine, the latter losing at most `FsyncInterval`. |
| `MaxAge` | none | A batch older than this when its turn comes is not sent: it ends as expired, kept when `DeadLetterOn` has `Expired`. Checked when the reader reaches the batch, and while the circuit is open the wait ends when the next batch expires. A spool with nothing pending arms no timer. |
| `HotCacheMaxBytes` | 32 MiB | Memory for batches that were appended and not leased yet. Such a batch is sent from the memory it was written from, with no read from disk, and keeps its events, so `ServerRejectionCallback` and `ExportMaxRetriesCallback` get them. A batch over the budget, a batch that is retried and everything after a restart is read from disk, without events. `0` turns it off. |
| `DeadLetterOn`, `DeadLetterMaxBytes` | rejected and exhausted, a tenth of `MaxBytes` | See the dead letter queue. |
| `Budget`, `BudgetGuarantee`, `BudgetWeight` | none, 0, 1 | See sharing the disk. |
| `CheckpointInterval` | 1 s | |
| `CircuitThreshold`, `CircuitBackoff`, `CircuitBackoffMax` | 2, 1 s, 1 min | |
| `FileSystem` | the real one | Every file access goes through `System.IO.Abstractions`. |
| `TimeProvider` | system | Ages, intervals and the circuit. |

`DiskSpool.Statistics` is a snapshot of what the spool counted: bytes on disk, segments, pending, appended, recovered, done, rejected, exhausted, expired, not durable, evicted, dead lettered, truncated, corrupt, quarantined, write failures, the state of the circuit, and the units of the budget it holds (`BudgetUnits`, and `UnbudgetedSegments` for segments of an earlier run that found no free unit and take one as soon as there is). The same numbers are published as metrics.

## Configure it from configuration

`DiskSpoolConfiguration.Read` reads the options from an `IConfiguration` section, key by key and without reflection, and rejects a key it does not know. The channel reader of `Elastic.Ingest.Extensions.DependencyInjection` accepts a `Spool` section next to the buffer keys and leaves it to this reader:

```json
{ "Elastic": { "ExportMaxRetries": 5, "Spool": { "Directory": "/var/lib/myapp/spool", "MaxBytes": 2147483648, "MaxAge": "1.00:00:00", "FullMode": "DropOldest", "DeadLetterOn": "Rejected, Exhausted, Expired" } } }
```

```csharp
services.AddIngestChannel<LogEvent>(context, section, (_, o) =>
    o.BufferOptions.Spool = new DiskSpool(DiskSpoolConfiguration.Read(section.GetSection("Spool"))));
```

## Connect a pipe

The spool takes bytes from a `PipeReader` and gives them to one, so it can sit between two connections: a proxy that accepts a bulk request and takes it out of the request before the destination is up, or a pipeline that reads from a socket.

```csharp
// in: an ASP.NET endpoint; the request is on disk when the call returns
app.MapPost("/_bulk", async (HttpRequest request, DiskSpool spool, CancellationToken ct) =>
{
    var result = await spool.AppendFromAsync(request.BodyReader, RecordSplitters.BulkOperations,
        new PipeAppendOptions { Target = "logs-app-default/_bulk" }, ct);
    return result.NotDurableRecords == 0 ? Results.Accepted() : Results.StatusCode(503);
});

// out: copy the backlog to a connection; a batch leaves the spool when the pipe was advanced past it
var reader = spool.CreateReader();
await reader.CopyToAsync(destinationPipeWriter, ct);
reader.Complete();
```

- **Records are cut as they are read.** `RecordSplitters.BulkOperations` finds the end of a bulk operation (the action line and, unless it is a `delete`, the source line) by reading the name of the action; `RecordSplitters.Lines` cuts lines; a `RecordSplitter` of your own says how long the first record is. Nothing is parsed or rewritten, and each record is copied once, into the batch that goes to disk. Bytes that end in the middle of a record, a record over `MaxRecordBytes`, and an action that is not index, create, update or delete throw `InvalidDataException`.
- **What was read is on disk before the next wait.** A batch is appended when it holds `BatchMaxRecords` or `BatchMaxBytes`, and before the read waits for more bytes. With `FullMode.Wait` a full spool makes the call wait, and so slows the sender through its pipe. A spool that refuses a batch ends the call and reports its records as `NotDurableRecords`.
- **The reader is the memory of the spool.** `CreateReader` leases batches ahead, up to `maxBufferedBytes`, and shows them as one stream without copying a byte. Advance a batch's last byte and its records are done; complete the reader and the batches that were not advanced past go back to the spool, to be read again, so a half-copied batch is delivered again, as with a channel (at least once). Complete it with the exception that stopped the copy, and it counts as a failed request for the circuit of the spool. Use the reader instead of a channel on the same spool, not next to it.
- **The target travels with the records.** `PipeAppendOptions.Target` is what `RecordBatch.Target` is for a channel: the bulk path and query, kept in the segment.

## The dead letter queue

```csharp
var spool = new DiskSpool(new DiskSpoolOptions { Directory = dir, DeadLetterOn = DeadLetterReason.Rejected | DeadLetterReason.Exhausted | DeadLetterReason.Expired });
// ... the channel runs; later, in an admin command or a job:
var letters = await spool.DeadLetters!.ReadAsync(100, ct);
foreach (var letter in letters)
    Console.WriteLine($"{letter.Reason} {letter.Status} {Encoding.UTF8.GetString(letter.Record.Span)} {Encoding.UTF8.GetString(letter.Error.Span)}");
await spool.DeadLetters.AcknowledgeAsync(letters, ct); // done with these: their segments can go

// or put the ones that ran out of retries back in the spool, to be sent again
var replayed = await spool.DeadLetters.ReplayAsync(100, l => l.Reason == DeadLetterReason.Exhausted, ct);
```

`ReplayAsync` reads up to the number of letters, appends the ones the predicate picks as new batches and acknowledges every letter it read, picked or not; when the spool cannot take them, it throws and acknowledges nothing.

A channel owns the spool it is given and disposes it, so read the letters while the channel runs, or open the spool again when it does not.

## Share the disk between spools

Spools of several channels can share a `GuaranteedBudget` from `Elastic.Channels`. One unit is one segment file, so the budget bounds the segments of all spools together, while each spool keeps its own `MaxBytes`.

```csharp
var disk = new GuaranteedBudget(total: 64, BudgetOrder.Weighted);
var logs = new DiskSpoolOptions { Directory = "/var/spool/logs", Budget = disk, BudgetGuarantee = 8, FullMode = SpoolFullMode.DropOldest };
var traces = new DiskSpoolOptions { Directory = "/var/spool/traces", Budget = disk, BudgetGuarantee = 8, BudgetWeight = 2 };
```

A spool is guaranteed its units and may borrow what nobody guarantees. A spool in `DropOldest` mode that borrowed gives its oldest idle segments back, as evicted, when a spool inside its guarantee needs one; a spool in `Wait` mode is never asked.

## Metrics

A spool publishes a `System.Diagnostics.Metrics.Meter` named `Elastic.Channels.DiskSpooling` (`DiskSpool.MeterName`). Every instrument is observed, so nothing is counted on the hot path, and each measurement has the `elastic.spool.directory` tag.

| Instrument | What it is |
|---|---|
| `elastic.channels.spool.hot.bytes` | memory held by the hot cache |
| `elastic.channels.spool.bytes`, `.segments`, `.records.pending`, `.budget.units` | what is on disk, and the units of a shared budget it holds |
| `elastic.channels.spool.circuit.state` | `0` closed, `1` open, `2` half open |
| `elastic.channels.spool.records.appended`, `.not_durable`, `.dead_lettered` | records written, not written, and kept in the dead letter queue |
| `elastic.channels.spool.records.ended` | records that left the spool, tag `outcome`: `done`, `rejected`, `exhausted`, `expired`, `evicted` |
| `elastic.channels.spool.batches.corrupt`, `.write.failures` | batches skipped for a bad checksum, and disk errors |

```csharp
services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Elastic.Channels.DiskSpooling"));
```

## What it costs

A batch of 1000 records of 200 bytes (200 KB), on the real file system of an Apple silicon laptop, short run of `dotnet run -c Release --project benchmarks/Elastic.Ingest.Elasticsearch.Benchmarks -- --disk-spool --short` (numbers move with the disk, run it on yours):

| Durability | Append | Append, read back and end |
|---|---|---|
| `OsBuffered` | 35 µs | 99 µs |
| `FsyncInterval` (default) | 137 µs | 129 µs |
| `FsyncPerBatch` | 3.5 ms | 3.8 ms |

An append allocates about 1 KB, whatever the size of the batch: the bytes are written from a pooled buffer. Reading a batch back allocates the result array of the caller and a pooled buffer.

Through a channel, against a local bulk server (`dotnet run -c Release --project benchmarks/Elastic.Ingest.Elasticsearch.HttpBenchmarks -- --events 1000000 --concurrency 4 --batch 5000 --spool none,osbuffered,fsyncinterval,fsyncperbatch`, 4 producers, 4 exports at once, batches of 5000, 180 byte documents, the same laptop, one run each):

| Spool | events/s | allocated per event | lost |
|---|---|---|---|
| none | 2,272,000 | 211 B | 0 |
| `OsBuffered` | 682,000 | 267 B | 0 |
| `FsyncInterval` | 663,000 | 258 B | 0 |
| `FsyncPerBatch` | 792,000 | 258 B | 0 |

A spool costs about two thirds of the throughput of a channel that talks to a server that answers at once; with a real cluster the exports are the limit, not the disk. The four runs differ by more than the modes do (`FsyncPerBatch` is not faster than `OsBuffered`): take them as the same order of magnitude, and measure on your disk. Serving a batch from the hot cache instead of reading it back changed none of the numbers: the append and the batch arrays are the cost, not the read. The 70 bytes per event it allocates more are the arrays a record batch needs (the ends, the events, the result of each record); the bytes themselves are pooled.

In `FsyncPerBatch` the producers can outrun the disk: a write that waits more than a second for room in the inbound buffer is refused (`TryWrite` and `WaitToWriteAsync` return `false`), as with any full channel, and counts as reported, not lost.

## How it is stored

A directory holds `segments/{sequence}.seg`, a `checkpoint` file with two slots, a `.lock`, and a `dlq/` with the dead letters, a `quarantine/` for segments that cannot be read. A segment starts with a 64 byte header and the target its records are sent to (for Elasticsearch the bulk path and query, so a backlog is replayed with the settings it was written under, even after you change the configuration) and holds one frame per batch: a length, the number of records, a checksum, the end of each record, and the bytes. A segment closes when the next batch would take it past `SegmentMaxBytes`, and is deleted when all its frames ended and the checkpoint on disk is past it: the checkpoint is made durable first, then the file goes.

Recovery reads the checkpoint, deletes the segments before it, and scans the rest. A torn last frame, which is what a crash leaves, is cut off. A frame in the middle whose checksum fails is skipped and counted. A segment with an unknown header is moved to `quarantine/`.

For the design, with the state machines, see [the design page](https://github.com/elastic/elastic-ingest-dotnet/blob/main/docs/architecture/disk-spool.md).
