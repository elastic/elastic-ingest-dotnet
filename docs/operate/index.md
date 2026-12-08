---
navigation_title: Operate and tune
---

# Operate and tune

You have documents flowing. This section is for keeping them flowing: making them faster, working out why they are not, and testing the code that writes them.

| Page | Read it when |
|------|--------------|
| [Performance tuning](performance-tuning.md) | Throughput is lower than the cluster can take, or memory is higher than you want |
| [Troubleshooting](troubleshooting.md) | Documents are missing, a bootstrap fails, or the channel is slow to stop |
| [Testing your ingest code](testing.md) | You want a test that does not need a cluster and does not sleep |

Two other places help when you operate the library:

- [Failure handling](../channels/failure-handling.md) says what happens to every document, and which callback tells you.
- [Logging and diagnostics](../channels/logging-and-diagnostics.md) and [metrics](../channels/metrics.md) show what a running channel does.

Next in the path: [how it works](../architecture/index.md), for the design behind these numbers.
