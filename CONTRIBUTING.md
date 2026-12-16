# Contributing to Reqnroll.IdeSupport

Thanks for your interest in contributing. This repo hosts a shared LSP server plus per-IDE
clients — most contributor workflows are area-specific, so start with the guide for the part
you're touching:

| Area | Guide |
|---|---|
| LSP server (`src/LSP/`) — parsing, discovery, diagnostics, all protocol handlers | [src/LSP/CONTRIBUTING.md](src/LSP/CONTRIBUTING.md) |
| Visual Studio extension (`src/VisualStudio/`) | [src/VisualStudio/CONTRIBUTING.md](src/VisualStudio/CONTRIBUTING.md) |
| VS Code extension (`src/VSCode/`) | [src/VSCode/CONTRIBUTING.md](src/VSCode/CONTRIBUTING.md) |
| Rider plugin (`src/Rider/`) | [src/Rider/CONTRIBUTING.md](src/Rider/CONTRIBUTING.md) |

If your change touches more than one area (a new feature usually touches the server plus at least
one client), read the guides for each area you touch — build/test/debug workflows differ
significantly between the .NET server/VS pieces, the TypeScript VS Code piece and the Kotlin Rider
piece.

## Before you start

- [docs/README.md](docs/README.md) is the index of the developer documentation, with a map of the
  repository.
- Skim [docs/LSP-IDE-Support-Overview.md](docs/LSP-IDE-Support-Overview.md) for scope and
  non-goals, and [docs/LSP-IDE-Support-Open-Questions.md](docs/LSP-IDE-Support-Open-Questions.md)
  for open questions, accepted limitations and settled decisions — a good fraction of "is X supposed to work like this?"
  questions are already answered (or explicitly marked unresolved) there.
- Check the [Issues](../../issues) tab for existing tracked defects/to-dos before starting
  something that might already be in flight.
- For anything non-trivial, a short design note (even a few sentences in the issue) before writing
  code saves rework — this project has a habit of discovering that the "obvious" approach doesn't
  actually work the way it looks (see the eager-startup and preload notes in
  [docs/architecture/client-visualstudio.md](docs/architecture/client-visualstudio.md) for an example of two rounds of exactly that).

## Prerequisites

You only need the tools for the areas you work on. Each area guide has the details.

| To work on | You need |
|---|---|
| LSP server | [.NET SDK](https://dotnet.microsoft.com/download) 10.0 or later |
| Visual Studio extension | The .NET SDK; Visual Studio 2022 or 2026 with the **Visual Studio extension development** workload and the **VisualStudio.Extensibility** component; the .NET Framework 4.8.1 targeting pack |
| VS Code extension | The .NET SDK; [Node.js](https://nodejs.org/) 22 or later; VS Code 1.96 or later |
| Rider plugin | The .NET SDK and JDK 21, or the devcontainer described in the [Rider guide](src/Rider/CONTRIBUTING.md). No local Rider install is required |

## Building

There's no single top-level build for every project in this repo, so build the piece you're
working on.

**LSP server** (net10.0, cross-platform):

```sh
dotnet build src/LSP/Reqnroll.IdeSupport.LSP.Server/Reqnroll.IdeSupport.LSP.Server.csproj
```

**Visual Studio extension** (net481):

```sh
dotnet build src/VisualStudio/Reqnroll.IdeSupport.VisualStudio.Extension/Reqnroll.IdeSupport.VisualStudio.Extension.csproj
```

This also publishes the LSP server self-contained (win-x64) into the VSIX under `LSPServer/` —
rebuild the extension after any server change to pick it up.

**VS Code extension** (TypeScript):

```sh
cd src/VSCode
npm ci
npm run build:server   # publishes the LSP server for your host platform
npm run compile
```

**Rider plugin** (Kotlin/IntelliJ Platform):

```sh
cd src/Rider
./gradlew buildPlugin   # publishes the LSP server for the host RID, then produces build/distributions/*.zip
./gradlew runIde        # launches a sandboxed Rider instance with the plugin loaded
```

The .NET projects (LSP server, VS extension) can also be opened as one workspace via
[`Reqnroll.IdeSupport.slnx`](Reqnroll.IdeSupport.slnx) in an IDE that supports the `.slnx` format
(Visual Studio 2022 17.13+, VS Code with the C# Dev Kit). The VS Code extension and Rider plugin
are separate npm/Gradle projects and aren't part of that solution.

## Running tests

```sh
# Shared Core unit tests (config/logging, VSTest logger, MTP reporter)
dotnet test tests/Core/Reqnroll.IdeSupport.Common.Tests/Reqnroll.IdeSupport.Common.Tests.csproj
dotnet test tests/Core/Reqnroll.IdeSupport.TestLogger.Tests/Reqnroll.IdeSupport.TestLogger.Tests.csproj
dotnet test tests/Core/Reqnroll.IdeSupport.TestReporter.MTP.Tests/Reqnroll.IdeSupport.TestReporter.MTP.Tests.csproj

# LSP core and binding connector unit tests
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests/Reqnroll.IdeSupport.LSP.Core.Tests.csproj
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Connector.Tests/Reqnroll.IdeSupport.LSP.Connector.Tests.csproj

# LSP server unit tests
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Reqnroll.IdeSupport.LSP.Server.Tests.csproj

# LSP server integration specs (Reqnroll .feature BDD, server hosted in-process)
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs/Reqnroll.IdeSupport.LSP.Server.Specs.csproj

# VS extension client-side unit tests
dotnet test tests/VisualStudio/Reqnroll.IdeSupport.VisualStudio.Tests/Reqnroll.IdeSupport.VisualStudio.Tests.csproj

# VS New Project / New Item wizard tests
dotnet test tests/VisualStudio/Reqnroll.IdeSupport.VisualStudio.Wizards.Tests/Reqnroll.IdeSupport.VisualStudio.Wizards.Tests.csproj

# Rider backend tests (.NET)
dotnet test src/Rider/dotnet/Reqnroll.IdeSupport.Rider.Backend.Tests

# VS Code extension tests (downloads VS Code and runs in an Extension Development Host)
cd src/VSCode && npm ci && npm run compile && npm test

# Rider plugin tests (Kotlin, JUnit via Gradle)
cd src/Rider && ./gradlew test
```

## General workflow

- Branch from `main`; there is no long-lived `develop` branch.
- Keep commits scoped and use a `type(scope): summary` style commit message where it fits
  naturally (`feat(vs): …`, `fix(lsp): …`, `chore(vscode): …`) — not enforced, but it's the
  prevailing style in the history and makes `git log` skimmable.
- Add or update tests for the area you're changing (each area guide explains what's realistically
  testable and what isn't — VS-COM glue and similar host-only integration points generally aren't).
- Update the relevant design doc if your change alters as-built behavior described there — stale
  docs are worse than no docs. `docs/Archive/AsBuilt-Reconciliation-Reminder.md` is a live checklist for
  folding a shipped feature's as-built details back into the canonical design docs; use it as a
  template if you introduce a similar standalone implementation plan.
- Once an implementation plan doc in `docs/` is fully shipped, move it to `docs/Archive/` (see the
  existing entries there for the pattern) rather than leaving a "done" plan sitting alongside the
  active ones.

## Continuous integration

CI (`.github/workflows/ci.yml`, with the LSP server tests split out into
`.github/workflows/test-lsp.yml`) only builds and tests the clients whose paths changed. It covers
the Visual Studio extension, the VS Code extension and the Rider plugin (including its .NET
backend), and publishes the LSP server for win-x64, win-arm64, linux-x64, linux-arm64, osx-x64
and osx-arm64. The comment header at the top of `ci.yml` has the full job dependency graph.

The same workflow publishes the extensions to their marketplaces when run manually on `main` as a
production release — see the [release run-book](docs/runbooks/marketplace-release.md).

## End-user documentation

The source of the [published documentation](https://docs.reqnroll.net/latest/ide-support/) is in
[docs/site/ide-support/](docs/site/ide-support/), authored in MyST/Sphinx alongside the code that
implements the features it describes. To publish it, the manually run
[Publish docs](.github/workflows/publish-docs.yml) workflow copies it into
[reqnroll/Reqnroll](https://github.com/reqnroll/Reqnroll)'s `docs/ide-support/` — see
[docs/site/README.md](docs/site/README.md#publishing-to-docsreqnrollnet) for how.

## Changelog

[`CHANGELOG.md`](CHANGELOG.md) is written for the people who use the extensions. It follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and each IDE's release notes are made from it,
so the format is checked in CI (`pwsh tools/Changelog.ps1 Test` runs the same check locally).

When your pull request changes something a user can see, add one entry under `## [Unreleased]`, in the
section that fits: `### Added`, `### Changed`, `### Deprecated`, `### Removed`, `### Fixed` or
`### Security` (add the section if it is not there yet).

```markdown
- **VS Code:** Breakpoints can be set on steps in `.feature` files. (#453 by @your-handle)
```

- Start with the IDE it applies to: `**Visual Studio:**`, `**VS Code:**`, `**Rider:**`, a combination
  such as `**Visual Studio, Rider:**`, or `**All IDEs:**`. Each IDE's release notes only list its own
  entries.
- Describe what the user sees, in one or two sentences on one line, not how it was built. The technical
  details belong in the pull request description.
- End with the issue or pull request number and the GitHub handle of each contributor:
  `(#123, #124 by @alice, @bob)`. Write the number, not a link; the release notes turn it into one.
  Contributors are listed per release from these handles.
- Leave out changes no user notices: refactoring, tests, CI, documentation for contributors, and changes
  to telemetry events or queries.

A pull request that changes `src/` without changing `CHANGELOG.md` fails the **Changelog** check. If the
change has nothing a user can see, add the `internal` label to the pull request instead.

## Third-party notices

The Visual Studio VSIX, the VS Code `.vsix` and the Rider plugin zip each ship
[`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt), with the licence and copyright notice of every
third-party component they bundle: the NuGet packages of the extensions and of the LSP server, the
self-contained .NET runtime, the npm packages esbuild bundles into the VS Code extension and the jars in
the Rider plugin. The file is made from [`tools/ThirdPartyNotices/components.json`](tools/ThirdPartyNotices/components.json),
so do not edit it by hand.

Each package job in CI checks the package it built (`Check third-party notices`): the file must be in it,
unchanged, and every third-party binary in it must belong to a component in `components.json`. Binaries
are matched through the `deps.json` of the LSP server and connectors, and otherwise by file name. When a
dependency you add makes the check fail:

1. Add a component to `components.json`, or add the new package or file to the component it belongs to
   (one component per upstream project, so Roslyn's two packages share one):
   - `name`, `url`: the project's name and home page.
   - `license`: the `id` of an entry in `licenses`. Add the licence there first if it is new, with its
     text in `tools/ThirdPartyNotices/licenses/`. `perComponent: true` prints the text under each
     component, after its copyright notice (MIT and other short licences); otherwise it is printed once
     at the end of the file.
   - `copyright`: the copyright line(s) from the package's own licence file, or from its nuspec,
     `package.json` or pom when it has none.
   - `packages`: `nuget:<id>`, `npm:<name>` or `maven:<group>:<artifact>`; `*` matches any text.
   - `files`: the file names it ships under (`*` allowed), for binaries without a `deps.json`, such as
     the Visual Studio extension's, the .NET Framework connector's and Rider's jars. An exact name or id
     wins over a pattern, so `System.IO.Abstractions` is not taken for part of .NET by `System.*`.
2. Run `pwsh tools/ThirdPartyNotices.ps1 Build` and commit `THIRD-PARTY-NOTICES.txt` with it.
3. Check the package locally:
   `pwsh tools/ThirdPartyNotices.ps1 Check -Package <package> -NoticesEntry <path of the file in it> -Report`.
   `-Report` lists the component each binary was matched to.

The **Third-party notices** workflow runs the tool's tests and `pwsh tools/ThirdPartyNotices.ps1 Test`,
which fails when `THIRD-PARTY-NOTICES.txt` is not what `components.json` renders.

## Build versions

Every IDE package is versioned `<ReqnrollIdeSupportMainVersion>.<build number>`. `ReqnrollIdeSupportMainVersion` lives in
`build/Version.props` and is hand-bumped; CI supplies the build number (the run number). Local builds use
build number `99999`, so a local install sorts newer than any CI build. The .NET and Visual Studio builds
read this from `build/Version.props`, and the Rider build derives it from there when `-PpluginVersion` is
not passed. The VS Code `package.json` holds the same `<main>.99999` literal, so update it (and
`package-lock.json`) when bumping `ReqnrollIdeSupportMainVersion` — CI fails if they differ.

## Telemetry: dev vs prod Application Insights

There are two Application Insights resources, `reqnroll-ide-appinsights-dev` and
`reqnroll-ide-appinsights-prod`, and each client build is hard-wired to one of them at **build
time** (issue #1160). Everything defaults to **dev**; only a build that is meant to be released
uses **prod**. Set `REQNROLL_TELEMETRY_ENV=prod` (or `dev`) when building — the same variable is
read by all three clients:

| Client | Where the connection strings live | Build-time switch |
|---|---|---|
| Visual Studio | `src/VisualStudio/Reqnroll.IdeSupport.VisualStudio.VSSDKIntegration/Telemetry/InstrumentationKey.{Dev,Prod}.txt` | MSBuild property `TelemetryEnvironment` (`Dev`/`Prod`), defaulting from `REQNROLL_TELEMETRY_ENV` |
| VS Code | `src/VSCode/src/telemetryConnections.ts` | `scripts/generate-telemetry-environment.mjs` (the `precompile`/`prewatch` npm hooks) writes the git-ignored `src/generated/telemetryEnvironment.ts` |
| Rider | `src/Rider/src/main/kotlin/net/reqnroll/idesupport/rider/telemetry/TelemetryConnections.kt` | Gradle task `generateTelemetryBuildConfig` (`-PtelemetryEnv=prod` or the environment variable) generates `TelemetryBuildConfig` |

`prod` only takes effect for a non-development build: a VS **Debug** build, the VS Code **F5**
(Extension Development) host and Rider's **`runIde`** sandbox always use the dev resource, whatever
`REQNROLL_TELEMETRY_ENV` says, so a stray `prod` in your shell can't send a debugging session to prod.

A `prod` build fails fast while a prod connection string is still a `TODO` placeholder. CI runs
are `dev` unless the workflow is started manually with `telemetry_env = prod`. Every CI workflow also sets `REQNROLL_TELEMETRY_ENABLED=0`, so test runs never send events to either resource. The
connection strings are not secrets (they ship inside every client), so they are committed.

Whether telemetry is sent is controlled only by `REQNROLL_TELEMETRY_ENABLED` (unset or `1` = on,
anything else = off). A build you launch from the IDE (VS Debug, VS Code F5, Rider `runIde`) always
sends to the dev resource — there is no extra step. Optionally set
`REQNROLL_DEBUG_TELEMETRY_CONNECTION_STRING` to your own Application Insights connection string to
redirect it, replacing the embedded one — see [src/LSP/CONTRIBUTING.md](src/LSP/CONTRIBUTING.md#debugging) and
[docs/Telemetry-Events-Inventory.md](docs/Telemetry-Events-Inventory.md).

## Reporting bugs / requesting features

Use the [Issues](../../issues) tab. Include, where relevant: which IDE (VS/VS Code/Rider), repro steps
against a minimal `.feature`/`.cs` pair if possible, and the runtime logs described in the
area-specific CONTRIBUTING guide (server-debug + client-inspector logs together are usually what's
needed to diagnose an LSP-protocol-level issue).

To get more verbose logs out of the server itself when reproducing a bug, see
[src/LSP/CONTRIBUTING.md](src/LSP/CONTRIBUTING.md#server-logging-and-trace-verbosity) for the
`--log-level`/`--protocol-log-level`/`--trace` command-line flags, and the client guides for
how to raise them from each IDE.
