# Working in elastic-ingest-dotnet

The build is a F# project in `build/scripts`. Run it with `./build.sh <target>` (`build.bat` on Windows); `./build.sh --help` lists the targets.
The .NET SDK comes from `global.json`.

| Command | What it does |
|---|---|
| `./build.sh build` | Clean, then build the solution (Release) |
| `./build.sh test` | Build, then run the unit tests (Channels, Ingest.Elasticsearch, Mapping, AgentBuilder). The integration tests are not part of it |
| `./build.sh release` | Test, then pack and validate the NuGet packages. Does not publish |
| `./build.sh clean` | Delete build output |

Add `-s` to run a target without the targets it depends on. To run one test project: `dotnet test --project tests/<project>/<project>.csproj -c Release`.

## Layout

- `src/Elastic.Channels`: the buffered channel core. It does not depend on Elastic.Transport.
- `src/Elastic.Ingest.Transport`, `src/Elastic.Ingest.Elasticsearch`: channels, `BulkSender`, strategies and orchestrators on Elastic.Transport.
- `src/Elastic.Mapping`, `src/Elastic.Mapping.Generator`: mapping runtime and source generator. The generator ships inside the Mapping package.
- `src/Elastic.Ingest.Apm`, `src/Elastic.Ingest.OpenTelemetry`: not packable.
- `docs/`: the docs-builder site (`docs/_docset.yml` lists every page). `docs/architecture/complexity-findings.md` records open design decisions.

## Rules that bite

- **Warnings are errors** (`TreatWarningsAsErrors`).
- **Target frameworks**: the libraries target `netstandard2.0`, `netstandard2.1`, `net8.0`, `net10.0` and `net11.0` (Mapping: `netstandard2.0`, `net8.0`, `net10.0`).
  Code in a library must compile on every one of them.
- **A refactor keeps behaviour identical**, diagnostics and output included. Compare test counts per target framework before and after, and
  break the code on purpose to see the tests fail.
- **Timing in the channel** goes through the `TimeProvider` of `BufferOptions`. Tests use a fake clock; do not add `Task.Delay` or `DateTime.UtcNow` to a code path a test covers.
- **Releases** are cut from a tag, by CI. Do not create tags or releases by hand.
