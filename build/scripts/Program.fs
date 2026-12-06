// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

module Program

open System
open System.IO
open Nullean.Runna.Fs
open Proc.Fs

type Target =
    /// Clean known output locations
    | Clean
    /// Run build
    | Build
    /// Run build then tests
    | Test
    /// Run build, tests, and create and validate the packages shy of publishing them
    | Release
    /// Run the full release
    | Publish
    /// Undocumented, dependent target
    | PristineCheck
    /// Undocumented, dependent target
    | GeneratePackages
    /// Undocumented, dependent target
    | ValidatePackages
    /// Undocumented, dependent target
    | GenerateReleaseNotes
    /// Undocumented, dependent target
    | CreateReleaseOnGithub

let private testProjects =
    [ "tests/Elastic.Channels.Tests"
      "tests/Elastic.Ingest.Elasticsearch.Tests"
      // unit tests that did not run in CI: the mapping source generator and the Agent Builder client
      "tests/Elastic.Mapping.Tests"
      "tests/Elastic.Clients.AgentBuilder.Tests" ]

[<EntryPoint>]
let main argv =
    // make sure we run from the root of the repository, wherever the build was started
    Paths.Root |> ignore

    let app = RunnaApp<Target>("./build.sh", None)
    let cleanCheckout =
        app.Option<bool>("--clean-checkout", short = "-c", desc = "Skip the clean checkout check that guards the release/publish targets: -c false", defaultValue = true)
    let token =
        app.Option<string>("--token", desc = "Token to be used to authenticate with github", defaultValue = "")

    // https://github.com/dotnet/sdk/issues/53783: with an empty tool resolver cache, as on a fresh CI runner, the
    // restore of a manifest with a RID-specific tool fails with "The command ... is not contained in the package ...".
    // The first attempt fills the cache, so the second one succeeds. Each target that runs a tool starts with it.

    // the version MinVer derives, without its own diagnostics lines
    let currentVersion =
        lazy (
            if ProcNet.Proc.Start("dotnet", "tool", "restore").ExitCode <> Nullable 0 then
                ProcNet.Proc.Exec("dotnet", "tool", "restore") |> ignore
            let r = ProcNet.Proc.Start("dotnet", "minver", "-p", "canary.0", "-m", "1.0")
            (r.ConsoleOut |> Seq.find (fun l -> not (l.Line.StartsWith "MinVer:"))).Line )

    app.Bind <| function
        | Clean ->
            target [] {
                if Paths.Output.Exists then Paths.Output.Delete true
                sh $"dotnet clean" }

        | Build ->
            target [Clean] { sh $"dotnet build -c Release" }

        | Test ->
            target [Build] {
                for project in testProjects do
                    // A multi-targeted test project needs the full path of its project file: with a relative path the SDK
                    // looks for it a second time below the project directory, once per target framework.
                    let projectFile = Path.GetFullPath(Path.Combine(project, Path.GetFileName project + ".csproj"))
                    sh $"dotnet test --project {projectFile} -c Release --report-github" }

        | PristineCheck ->
            step [] {
                let! status = text $"git status --porcelain"
                match cleanCheckout.Value, String.IsNullOrWhiteSpace status with
                | _, true -> printfn "The checkout folder does not have pending changes, proceeding"
                | false, _ -> printfn "Checkout is dirty but -c false was specified to ignore this"
                | _ -> failwith "The checkout folder has pending changes, aborting" }

        | GeneratePackages ->
            step [] {
                let output = Paths.RootRelative Paths.Output.FullName
                sh $"dotnet pack -c Release -o {output}" }

        | ValidatePackages ->
            step [] {
                let version = currentVersion.Value
                let! sha = text $"git rev-parse HEAD"
                let informational = if Paths.IncludeGitHashInInformational then sprintf "%s+%s" version sha else version

                let output = Paths.RootRelative Paths.Output.FullName
                let packages =
                    Paths.Output.GetFiles("*.nupkg")
                    |> Seq.sortByDescending (fun f -> f.CreationTimeUtc)
                    |> Seq.map (fun p -> Paths.RootRelative p.FullName)
                    |> Seq.toList
                let jenkinsOnWindows =
                    if not (isNull (Environment.GetEnvironmentVariable "JENKINS_URL")) && OperatingSystem.IsWindows()
                    then ["-r"; "true"] else []

                // nupkg-validator targets net10.0 and loads every lib/<tfm> assembly of the package, so on a net10.0 runtime it
                // cannot read the net11.0 one. Let it run on the newest runtime that is installed, the prerelease one the SDK pin
                // brings included.
                Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD", "LatestMajor")
                Environment.SetEnvironmentVariable("DOTNET_ROLL_FORWARD_TO_PRERELEASE", "1")

                for package in packages do
                    sh $"dotnet nupkg-validator {package} -v {informational} -k {Paths.SignKey} -t {output} {jenkinsOnWindows}" }

        | GenerateReleaseNotes ->
            step [] {
                let version = currentVersion.Value
                let output = Paths.RootRelative (Path.Combine(Paths.Output.FullName, sprintf "release-notes-%s.md" version))
                let owner, repo = (let p = Paths.Repository.Split("/") in p.[0], p.[1])
                let tokenArgs = if String.IsNullOrEmpty token.Value then [] else ["--token"; token.Value]
                sh $"dotnet release-notes {owner} {repo} --version {version} --label enhancement \"New Features\" --label bug \"Bug Fixes\" --label documentation \"Docs Improvements\" {tokenArgs} --output {output}" }

        | CreateReleaseOnGithub ->
            step [] {
                let version = currentVersion.Value
                let notes = Paths.RootRelative (Path.Combine(Paths.Output.FullName, sprintf "release-notes-%s.md" version))
                let owner, repo = (let p = Paths.Repository.Split("/") in p.[0], p.[1])
                let tokenArgs = if String.IsNullOrEmpty token.Value then [] else ["--token"; token.Value]
                sh $"dotnet release-notes {owner} {repo} create-release --version {version} --body {notes} {tokenArgs}" }

        | Release ->
            command {
                requires [PristineCheck; Test]
                composes [GeneratePackages; ValidatePackages; GenerateReleaseNotes] }

        | Publish ->
            command {
                requires [Release]
                composes [CreateReleaseOnGithub] }

    app.RunAsync(argv).GetAwaiter().GetResult()
