# Contributing

Contributing back to these projects is very much appreciated. Whether you feel the need to change a single character or have a go at implementing a new integration, no pull request (PR) is too small or too big.

In fact many of our most awesome features/fixes have been provided to us by [these wonderful folks](https://github.com/elastic/elastic-ingest-dotnet/graphs/contributors) to which we are forever indebted. 

It's usually best to open an issue first to discuss a feature or bug, before opening a pull request. Doing so can save time and help further determine the fundamentals of an issue.

## Code of Conduct

Please read the Elastic [Community Code of Conduct](https://www.elastic.co/community/codeofconduct) to understand our stance on community engagement.

## Sign the CLA

We do ask that you sign the [Elasticsearch CLA](https://www.elastic.co/contributor-agreement) before we can accept pull requests from you. 

## Coding Styleguide

Please install the [Editorconfig Visual Studio extension](https://visualstudiogallery.msdn.microsoft.com/c8bccfe2-650c-4b42-bc5c-845e21f96328) this will automatically switch to our indentation, whitespace, newlines settings while working on our project **while leaving your default settings intact**.

In most cases we won't shun a PR just because it uses the wrong indentation settings, though it'll be **very** much appreciated if it is already done!

## Tests

PRs with tests are more likely to be reviewed faster because it makes the job of reviewing the PR much easier. That being said,
we respect that you may be fixing a bug for yourself and may not have the time or energy to submit a PR with complete tests. 

In those cases we tend to pull your code locally and write tests ourselves, but this may mean your PR might sit idle longer than you would like.

# Building the solution

The build is a F# project in `build/scripts`, on [Runna](https://github.com/nullean/runna). [mise](https://mise.jdx.dev) installs the toolchain
and runs it:

```
mise install
mise run build
```

`mise install` reads the .NET SDK from `global.json`. `mise tasks ls` lists the tasks, and `-s` runs one task without the tasks it depends on.
Without mise, `./build.sh build` (`.\build.bat build` on Windows) does the same thing. You can also compile the solution in your IDE, but the
build script is much faster for a full run.

## Tests

The `tests` folder contains unit tests and integration tests.

```
mise run test
```

builds the solution and runs the unit tests: `Elastic.Channels.Tests`, `Elastic.Ingest.Elasticsearch.Tests`, `Elastic.Mapping.Tests` and
`Elastic.Clients.AgentBuilder.Tests`. To run one project:

```
dotnet test --project tests/Elastic.Channels.Tests/Elastic.Channels.Tests.csproj -c Release
```

The integration tests (`Elastic.Ingest.Elasticsearch.IntegrationTests`, and the AgentBuilder and Extensions.AI ones) are not part of `./build.sh test`.
The Elasticsearch ones start an Elasticsearch themselves (`Elastic.Elasticsearch.Ephemeral`), or use a cluster you set in user secrets. The AgentBuilder ones need a Kibana URL or
Cloud ID and an API key in user secrets. `tests/README.md` has the secrets.

Timing in the channel runs on a `TimeProvider`, so tests of delays and timeouts use a fake clock and do not wait.

## Documentation

The docs are a [docs-builder](https://github.com/elastic/docs-builder) site in `docs/`. A new page needs an entry in `docs/_docset.yml`.
