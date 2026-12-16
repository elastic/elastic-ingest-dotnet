# Elastic.Ingest.Pipelines

A host for many pipelines on [Elastic.Channels](https://www.nuget.org/packages/Elastic.Channels): each is `in -> processor -> out`, and the host shares budgets between them by priority class. Preview, not packed yet. The design is in `docs/architecture/pipeline-host.md`.

```csharp
var host = new PipelineHostBuilder(options)
    .AddPipeline<LogLine, LogDoc>("logs", "critical",
        batch => batch.Where(l => l.Level != "debug").Select(Enrich),      // a LINQ query, or Processors.Map / Filter / Then
        p => p.AddOutput("es", ctx => ElasticsearchOutput(ctx), spooled: true)
              .MeasuredBy(l => l.Message.Length))
    .Build();

await host.StartAsync(ct);                                  // or add it as an IHostedService
var logs = host.Get<LogLine, LogDoc>("logs");
await logs.WriteBatchAsync(page);                           // a batch: processed where it is written, no channel
logs.TryWrite(line);                                        // one event: batched by a channel that is created on the first one
```

An output is any `ChannelWriter<T>`, so every channel of Elastic.Channels plugs in. A spool is a channel option: give `ctx.OpenSpool()` to `BufferOptions.Spool`.
