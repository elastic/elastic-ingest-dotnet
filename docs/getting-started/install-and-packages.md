---
navigation_title: Install and packages
---

# Install and packages

Most applications need one package.

```shell
dotnet add package Elastic.Ingest.Elasticsearch
```

It brings `Elastic.Mapping` (attributes and the source generator), `Elastic.Ingest.Transport`, `Elastic.Channels` and `Elastic.Transport` along as dependencies.

## Which package for what

| Package | Install it when | Depends on |
|---------|-----------------|------------|
| `Elastic.Ingest.Elasticsearch` | You write documents to Elasticsearch: channels, `BulkSender`, targets, steps, workflows and the helpers | `Elastic.Mapping`, `Elastic.Ingest.Transport` |
| `Elastic.Mapping` | You only want the mapping attributes and generated mappings, for example to create templates yourself | none of the others |
| `Elastic.Ingest.ElasticAgent` | You send events to the HTTP endpoint input of Elastic Agent | `Elastic.Channels`, `Elastic.Transport` |
| `Elastic.Ingest.Transport` | You build a channel for another HTTP destination on `Elastic.Transport` | `Elastic.Channels`, `Elastic.Transport` |
| `Elastic.Ingest.Extensions.DependencyInjection` | You register channels with `Microsoft.Extensions.DependencyInjection`, or want a channel to log what it exports, retries, rejects and loses to `ILogger`. See [dependency injection](../channels/dependency-injection.md) and [logging and diagnostics](../channels/logging-and-diagnostics.md) | `Elastic.Ingest.Elasticsearch`, `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Logging.Abstractions` |
| `Elastic.Channels` | You need a buffered, batching channel and Elasticsearch is not involved. See [using Elastic.Channels without Elasticsearch](../channels/standalone-channels.md) | none of the others |

`Elastic.Ingest.Apm` and `Elastic.Ingest.OpenTelemetry` are in the repository as examples of other channels. They are not published as packages.

## Target frameworks

| Package | Targets |
|---------|---------|
| `Elastic.Channels`, `Elastic.Ingest.Transport`, `Elastic.Ingest.ElasticAgent`, `Elastic.Ingest.Elasticsearch`, `Elastic.Ingest.Extensions.DependencyInjection` | `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0`, `net11.0` |
| `Elastic.Mapping` | `netstandard2.0`, `net8.0`, `net10.0` |

Some features need a newer target. `OutboundBufferMaxBytes` (a byte budget per batch) and `ItemExceedsBytesBudgetCallback` exist from `netstandard2.1` and `net8.0`, and not on `netstandard2.0`.

## The source generator needs C# 11

`Elastic.Mapping` ships a source generator inside the package. The code it generates uses raw string literals and file-scoped namespaces, so the project that declares a mapping context needs `<LangVersion>11.0</LangVersion>` or later. A project on an older language version gets the error `EMAP008` and nothing is generated. See [generator diagnostics](../mapping/generator-diagnostics.md).

## Native AOT and trimming

`Elastic.Ingest.Transport`, `Elastic.Ingest.ElasticAgent`, `Elastic.Ingest.Elasticsearch`, `Elastic.Ingest.Extensions.DependencyInjection` and `Elastic.Mapping` are marked AOT compatible on `net8.0` and later (the logging messages are source generated). Serialization uses `System.Text.Json`. For AOT, pass a source generated `JsonSerializerContext` (see [serialization](../reference/serialization.md)).

What CI proves: it publishes `examples/ingest-aot-smoketest` with `PublishAot` on Linux, macOS and Windows and runs it. That program declares a `[DataStream<T>]` mapping context, builds its `IngestChannel` from the generated type context, and uses `BulkSender`, `BulkSender.IngestAllAsync` and `channel.IngestAllAsync`. It fails when the generated data stream name, mappings JSON or hash is wrong.

What it does not prove: the one reflection fallback of `Elastic.Mapping`, `TypeFieldMetadataResolver`, which describes a type that is not in a mapping context. Its members carry `RequiresUnreferencedCode`, so a trimmed application is warned where it uses them. See [Elastic.Mapping](../mapping/index.md#native-aot-and-trimming).

## Elasticsearch versions

The library talks to Elasticsearch over HTTP with `Elastic.Transport`. Features that need a recent stack or serverless are marked where they are described: ILM runs only on self-managed clusters, data stream lifecycle and wired streams on serverless and recent stack versions (see [ILM and data stream lifecycle](../index-management/ilm-and-lifecycle.md) and [wired streams](../index-management/wired-streams.md)).

## Next

[Quick starts](quick-starts.md) shows the ways to write documents, and [getting started](index.md) walks through the first channel.
