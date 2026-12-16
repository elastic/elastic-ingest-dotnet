# Working in elastic-ingest-dotnet

`mise` bootstraps the toolchain and is the entry point: `mise install` once (it reads the .NET SDK from `global.json`),
then `mise run <task>`. `mise tasks ls` lists them. Each task runs one target of the build project in `build/scripts`
(F#, on [Runna](https://github.com/nullean/runna)); `./build.sh <target>` (`build.bat` on Windows) is the same thing.

| Task | What it does |
|---|---|
| `mise run build` | Clean, then build the solution (Release) |
| `mise run test` | Build, then run the unit tests (Channels, Ingest.Elasticsearch, Mapping, Mapping.Generator). The integration tests are not part of it |
| `mise run api` | Regenerate `api/*.api`, the committed public API per target framework |
| `mise run verify-api` | Fail when `api/` does not match the build |
| `mise run format` | Format the C# code with curb. CI fails a pull request that `mise run format-check` would change |
| `mise run pack` | Pack the NuGet packages and validate them |
| `mise run release` | Test, then pack and validate the packages. Does not publish |
| `mise run ci` | What CI runs on a push: formatting check, build, API check, tests, packages |
| `mise run clean` | Delete build output |

Add `-s` to run a target without the targets it depends on (`mise run test -s`). After changing a target of the build project, run
`mise run wrappers` to regenerate `.runna/`. To run one test project: `dotnet test --project tests/<project>/<project>.csproj -c Release`.

## Layout

- `src/Elastic.Channels`: the buffered channel core. It does not depend on Elastic.Transport.
- `src/Elastic.Channels.DiskSpooling`: the disk spool for a channel (`IChannelSpool`), over `System.IO.Abstractions`. Tests use a fault injecting file system.
- `src/Elastic.Ingest.ElasticAgent`: the channel for the HTTP endpoint input of Elastic Agent (no Elasticsearch dependency).
- `src/Elastic.Ingest.Transport`, `src/Elastic.Ingest.Elasticsearch`: channels, `BulkSender`, strategies and orchestrators on Elastic.Transport.
- `src/Elastic.Mapping`, `src/Elastic.Mapping.Generator`: mapping runtime and source generator. The generator ships inside the Mapping package.
- `src/Elastic.Ingest.Apm`, `src/Elastic.Ingest.OpenTelemetry`: not packable.
- `docs/`: the docs-builder site (`docs/_docset.yml` lists every page). `docs/architecture/complexity-findings.md` records open design decisions.

## Rules that bite

- **Public API changes** need `mise run api` and the PublicApi snapshot accepted
  (`SNAPSHOT_ACCEPT=1 dotnet test --project tests/Elastic.Ingest.PublicApi.Tests -c Release`). CI compares each pull request with its base
  and with the latest release on nuget.org (the `assembly-differ` check) and fails on a breaking change unless the
  `breaking-allowed` label is on the pull request.
- **Warnings are errors** (`TreatWarningsAsErrors`).
- **Target frameworks**: the libraries target `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0` and `net11.0` (Mapping: `netstandard2.0`, `net8.0`, `net10.0`).
  Code in a library must compile on every one of them.
- **A refactor keeps behaviour identical**, diagnostics and output included. Compare test counts per target framework before and after, and
  break the code on purpose to see the tests fail.
- **Timing in the channel** goes through the `TimeProvider` of `BufferOptions`. Tests use a fake clock; do not add `Task.Delay` or `DateTime.UtcNow` to a code path a test covers.
- **Every pull request carries a release label** (`pr-labels` checks it). `release-drafter` keeps a draft release from the labels of merged pull requests:
  `breaking` is a major release, `feature` and `enhancement` a minor one, anything else a patch. `.claude/skills/breaking-changes` says what is breaking.
  `scripts/sync-labels.sh` makes the repository's labels match `.github/labels.tsv`.
- **Nothing is released from a pull request.** Publishing the draft releases: it creates the tag, and `ci.yml` pushes the packages to nuget.org.
  `.claude/skills/releasing` says how: publish the latest draft with `gh`, and only when the user asks. Do not create tags or releases by hand.
