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

## What it guarantees

- **Durable at the batch.** The channel appends one batch per flush, in one write. `TryWrite` is unchanged and returns at once. A crash loses the events that were still in memory: at most one `OutboundBufferMaxLifetime` of events and what the inbound buffer holds.
- **At least once.** After a restart the spool starts at its checkpoint. Records that ended after the last checkpoint, which is written at most once per `CheckpointInterval`, are sent again. Use an `_id` with `create`, or a data stream where a duplicate is harmless.
- **Sent as they were written.** Each event is serialized once, to the bulk operation that goes on the wire, and a replayed batch is sent from those bytes without serializing again.
- **Bounded.** `MaxBytes` is a hard limit on the whole directory. When it is reached `FullMode` decides: `Wait` pushes back on the channel, `DropNewest` exports the batch from memory only, `DropOldest` evicts the oldest segments that nobody is exporting.
- **Nothing is lost silently.** A record the server refuses, or one that ran out of retries, ends: it is counted, handed to `DiskSpoolOptions.RecordEnded`, and kept in the dead letter queue (`DeadLetterOn`, default rejected and exhausted; evicted can be added). The letter is synced before the batch ends, so after a crash it can be there twice, not zero times. `spool.DeadLetters.ReadAsync`, `ReplayAsync` (puts records back in the spool) and `AcknowledgeAsync` work it. The queue is part of `MaxBytes` (`DeadLetterMaxBytes`, default a tenth) and drops its oldest letters, counted, when full.
- **An outage is not a loss.** After `CircuitThreshold` failed requests in a row the spool stops leasing, and the backlog waits on disk. It lets one batch through, with one attempt, when `CircuitBackoff` has passed, and closes when that one is delivered.

## Configure it from configuration

`DiskSpoolConfiguration.Read` reads the options from an `IConfiguration` section, key by key and without reflection, and rejects a key it does not know. The channel reader of `Elastic.Ingest.Extensions.DependencyInjection` accepts a `Spool` section next to the buffer keys and leaves it to this reader:

```json
{ "Elastic": { "ExportMaxRetries": 5, "Spool": { "Directory": "/var/lib/myapp/spool", "MaxBytes": 2147483648, "MaxAge": "1.00:00:00", "FullMode": "DropOldest", "DeadLetterOn": "Rejected, Exhausted, Expired" } } }
```

```csharp
services.AddIngestChannel<LogEvent>(context, section, (_, o) =>
    o.BufferOptions.Spool = new DiskSpool(DiskSpoolConfiguration.Read(section.GetSection("Spool"))));
```

## Share the disk between spools

Spools of several channels can share a `GuaranteedBudget` from `Elastic.Channels`. One unit is one segment file, so the budget bounds the segments of all spools together, while each spool keeps its own `MaxBytes`.

```csharp
var disk = new GuaranteedBudget(total: 64, BudgetOrder.Weighted);
var logs = new DiskSpoolOptions { Directory = "/var/spool/logs", Budget = disk, BudgetGuarantee = 8, FullMode = SpoolFullMode.DropOldest };
var traces = new DiskSpoolOptions { Directory = "/var/spool/traces", Budget = disk, BudgetGuarantee = 8, BudgetWeight = 2 };
```

A spool is guaranteed its units and may borrow what nobody guarantees. A spool in `DropOldest` mode that borrowed gives its oldest idle segments back, as evicted, when a spool inside its guarantee needs one; a spool in `Wait` mode is never asked.

## What it costs

A batch of 1000 records of 200 bytes (200 KB), on the real file system of an Apple silicon laptop, short run of `dotnet run -c Release --project benchmarks/Elastic.Ingest.Elasticsearch.Benchmarks -- --disk-spool --short` (numbers move with the disk, run it on yours):

| Durability | Append | Append, read back and end |
|---|---|---|
| `OsBuffered` | 35 µs | 99 µs |
| `FsyncInterval` (default) | 137 µs | 129 µs |
| `FsyncPerBatch` | 3.5 ms | 3.8 ms |

An append allocates about 1 KB, whatever the size of the batch: the bytes are written from a pooled buffer. Reading a batch back allocates the result array of the caller and a pooled buffer.

## Metrics

A spool publishes a `System.Diagnostics.Metrics.Meter` named `Elastic.Channels.DiskSpooling` (`DiskSpool.MeterName`). Every instrument is observed, so nothing is counted on the hot path, and each measurement has the `elastic.spool.directory` tag.

| Instrument | What it is |
|---|---|
| `elastic.channels.spool.bytes`, `.segments`, `.records.pending`, `.budget.units` | what is on disk, and the units of a shared budget it holds |
| `elastic.channels.spool.circuit.state` | `0` closed, `1` open, `2` half open |
| `elastic.channels.spool.records.appended`, `.not_durable`, `.dead_lettered` | records written, not written, and kept in the dead letter queue |
| `elastic.channels.spool.records.ended` | records that left the spool, tag `outcome`: `done`, `rejected`, `exhausted`, `expired`, `evicted` |
| `elastic.channels.spool.batches.corrupt`, `.write.failures` | batches skipped for a bad checksum, and disk errors |

```csharp
services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Elastic.Channels.DiskSpooling"));
```

## How it is stored

A directory holds `segments/{sequence}.seg`, a `checkpoint` file with two slots, a `.lock`, and a `dlq/` with the dead letters, a `quarantine/` for segments that cannot be read. A segment starts with a 64 byte header and holds one frame per batch: a length, the number of records, a checksum, the end of each record, and the bytes. A segment closes when the next batch would take it past `SegmentMaxBytes`, and is deleted when all its frames ended and the checkpoint on disk is past it: the checkpoint is made durable first, then the file goes.

Recovery reads the checkpoint, deletes the segments before it, and scans the rest. A torn last frame, which is what a crash leaves, is cut off. A frame in the middle whose checksum fails is skipped and counted. A segment with an unknown header is moved to `quarantine/`.

| Option | Default | |
|---|---|---|
| `SegmentMaxBytes` | 64 MiB | A batch is never split, so a larger one gets a segment of its own. |
| `MaxBytes` | 2 GiB | At least twice `SegmentMaxBytes`. |
| `FullMode` | `Wait` | `Wait`, `DropNewest`, `DropOldest`. |
| `Durability` | `FsyncInterval` | `OsBuffered` survives a crash of the process; `FsyncPerBatch` and `FsyncInterval` also a crash of the machine, the latter losing at most `FsyncInterval`. |
| `CheckpointInterval` | 1 s | |
| `CircuitThreshold`, `CircuitBackoff`, `CircuitBackoffMax` | 2, 1 s, 1 min | |
| `FileSystem` | the real one | Every file access goes through `System.IO.Abstractions`. |
| `TimeProvider` | system | Ages, intervals and the circuit. |

`DiskSpool.Statistics` is a snapshot of what the spool counted: bytes on disk, pending, appended, done, rejected, exhausted, not durable, evicted, truncated, corrupt and quarantined.

For the design, with the state machines, see [the design page](https://github.com/elastic/elastic-ingest-dotnet/blob/main/docs/architecture/disk-spool.md).
