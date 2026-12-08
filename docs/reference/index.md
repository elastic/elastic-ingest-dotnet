---
navigation_title: Reference
---

# Reference

Lookup pages: migration from 0.x, the vocabulary, how to extend the library, serialization, and where the public API is written down.

| Page | What it is |
|------|------------|
| [Migrating to 1.0](migration.md) | What changed from 0.x and how to port your code |
| [Removed channels](legacy-channels.md) | `DataStreamChannel`, `IndexChannel`, `CatalogIndexChannel` and `SemanticIndexChannel`, and their replacements |
| [Glossary](glossary.md) | The terms the documentation uses: target, step, workflow, layout and the rest |
| [Custom steps](custom-steps.md) | Write your own bootstrap or workflow step |
| [Serialization](serialization.md) | `System.Text.Json` settings, AOT contexts and custom event writers |

## The public API

The public API of each package is committed to the repository, one file per target framework, in the [`api/`](https://github.com/elastic/elastic-ingest-dotnet/tree/main/api) folder (for example `Elastic.Ingest.Elasticsearch.net10.0.api`). A change to it is reviewed in the pull request that makes it, and a build fails when the files and the code disagree. Pull requests are compared with the latest release on nuget.org, and a breaking change needs a label to merge.

Every package ships its XML documentation, so members have their descriptions in the editor. [Releases](https://github.com/elastic/elastic-ingest-dotnet/releases) on GitHub list what each version changed, and [migrating to 1.0](migration.md) lists what the move from 0.x broke.

## Where to ask

Questions and defects go to the [issue tracker](https://github.com/elastic/elastic-ingest-dotnet/issues). Include the library version, the callback output and, if you can, a test that reproduces it (see [testing](../operate/testing.md)).
