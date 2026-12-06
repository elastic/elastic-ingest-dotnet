---
name: releasing
description: Use when asked to release, tag, or publish a new Elastic.Ingest version, or to look at what the next release will contain.
---

# Releasing elastic-ingest-dotnet

A draft of the next release always exists: `release-drafter` rebuilds it on every push to `main` from the labels of the
merged pull requests (`.github/release-drafter.yml`), and `pr-labels` makes sure every pull request has one. So a
release is publishing the latest draft. Do not write notes, create tags or create releases by hand.

## Release

Publishing is irreversible (it pushes to nuget.org), so only do it when the user asks for a release.

1. Find the draft and show it to the user: its version and its notes.

   ```
   gh release list -R elastic/elastic-ingest-dotnet --limit 3
   gh release view <version> -R elastic/elastic-ingest-dotnet
   ```

2. Publish it:

   ```
   gh release edit <version> -R elastic/elastic-ingest-dotnet --draft=false
   ```

That creates the tag on `main` (the bare version, never `v1.2.0`) and starts `ci.yml` (`release: published`): it builds
and tests the tag, and pushes the packages to nuget.org (short-lived key from trusted publishing). Watch it with
`gh run list -R elastic/elastic-ingest-dotnet --workflow ci.yml --limit 1`.

## If the draft is wrong

Fix the labels, not the body: `gh pr edit <num> -R elastic/elastic-ingest-dotnet --add-label <label>`, then
`gh workflow run release-drafter.yml -R elastic/elastic-ingest-dotnet` to rebuild the draft. The version follows the
highest label since the last release: `breaking` is major, `feature` or `enhancement` minor, anything else patch. To
release another version, ask the user, who changes the tag of the draft in the GitHub UI.
