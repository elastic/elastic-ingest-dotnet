---
navigation_title: Architecture
---

# Architecture

Elastic.Ingest.Elasticsearch is built from three layered packages, each with a distinct responsibility.

## Packages

| Package | Responsibility |
|---------|---------------|
| `Elastic.Channels` | Thread-safe buffered channel with backpressure, batching, concurrent export, and retry |
| `Elastic.Ingest.Transport` | Integrates `Elastic.Transport` (`ITransport`) into the channel pipeline |
| `Elastic.Ingest.Elasticsearch` | Elasticsearch bulk API, composable strategies, orchestrators |

```
┌───────────────────────────────────┐
│  Elastic.Ingest.Elasticsearch     │  strategies, channels, orchestrators
├───────────────────────────────────┤
│  Elastic.Ingest.Transport         │  ITransport integration
├───────────────────────────────────┤
│  Elastic.Channels                 │  buffered channel infrastructure
└───────────────────────────────────┘
```

You only need to install `Elastic.Ingest.Elasticsearch`. The other packages are pulled in as transitive dependencies.

## Read in this order

This section explains the design. You do not need it to use the library, but it answers why the channel behaves the way it does.

1. [Push model](push-model.md): how the two-stage buffer moves documents from producers to Elasticsearch
2. [Channel hierarchy](channel-hierarchy.md): the class hierarchy from `BufferedChannelBase` to `IngestChannel<T>`
3. [Transport layer](transport-layer.md): how `Elastic.Ingest.Transport` bridges channels and Elasticsearch
4. [Channel lifecycle](channel-lifecycle.md): the phases a channel goes through, and the rules that hold in each
5. [The exporter](exporter.md): the push and pull fronts that feed the export
6. [Export concurrency](export-concurrency.md) and [adaptive concurrency](adaptive-concurrency.md): how many exports run at once, and how that follows the server
7. [State machines](state-machines.md): every state machine of the library, with diagrams generated from their specifications
8. [Where the complexity is](complexity-findings.md): what was measured, what was changed because of it, and what was left alone

For the numbers in practice, see [performance tuning](../operate/performance-tuning.md). Next in the path: [reference](../reference/index.md).
