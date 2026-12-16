# Reqnroll.IdeSupport

[LSP (Language Server Protocol)](https://microsoft.github.io/language-server-protocol/)-based IDE support for [Reqnroll](https://reqnroll.net/), the open-source Gherkin/BDD test
framework for .NET. One shared LSP server drives Gherkin syntax highlighting, diagnostics,
navigation, completions, formatting, and refactoring across multiple IDEs, intended to replace the legacy
monolithic [`Reqnroll.VisualStudio`](https://github.com/reqnroll/Reqnroll.Visualstudio) VS
extension and the legacy [`Reqnroll.Rider`](https://github.com/reqnroll/Reqnroll.Rider) plugin with a design
that works the same way in Visual Studio, VS Code, and Rider.

> **Status:** Preview / active development. The Visual Studio, VS Code, and Rider clients are all
> functional, cover most of the planned feature set, and are published as Preview extensions on the
> [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=Reqnroll.reqnroll-ide-support-vs),
> the [VS Code Marketplace](https://marketplace.visualstudio.com/items?itemName=Reqnroll.reqnroll-ide-support-vscode)
> and the [JetBrains Marketplace](https://plugins.jetbrains.com/plugin/35337-reqnroll-extension-preview-). See
> [Open Questions register](docs/LSP-IDE-Support-Open-Questions.md) for what's still
> unresolved and the [Issues](../../issues) tab for tracked defects and to-dos. Not yet promoted
> as the recommended replacement for the legacy extensions — see
> [Overview §7](docs/LSP-IDE-Support-Overview.md#7-distribution-and-the-legacy-extensions) for the
> promotion criteria.

## Why this exists

The legacy `Reqnroll.VisualStudio` extension is a single VS-SDK codebase with no path to VS Code,
and the legacy Rider plugin is a separate codebase with nothing shared between them. This project extracts the Gherkin-editing intelligence (parsing, diagnostics, step
matching, navigation, formatting) into a standalone [Language Server Protocol](https://microsoft.github.io/language-server-protocol/)
server, so each IDE only needs a thin client. See
[docs/LSP-IDE-Support-Overview.md](docs/LSP-IDE-Support-Overview.md) for the full goals,
non-goals, and phased roadmap.

## Repository layout

```
src/
  Core/
    Reqnroll.IdeSupport.Common                    ← shared config/logging/analytics contracts
    Reqnroll.IdeSupport.TestLogger                 ← VSTest logger reporting test outcomes to the LSP server
    Reqnroll.IdeSupport.TestReporter.MTP           ← the Microsoft.Testing.Platform counterpart of TestLogger
    Reqnroll.IdeSupport.TestReporter.Common        ← outcome wire format shared by both reporters and the Rider backend
    Reqnroll.IdeSupport.TestReporter.Session       ← LSP server session lookup shared by the MTP reporter and the Rider backend
  LSP/
    Reqnroll.IdeSupport.LSP.Core                   ← Gherkin parser, binding registry, match cache (netstandard2.0)
    Reqnroll.IdeSupport.LSP.Server                 ← the LSP server itself (OmniSharp.Extensions.LanguageServer host)
    Reqnroll.IdeSupport.LSP.Connector              ← out-of-process reflection-based binding discovery, per-TFM
                                                     (its .Models project holds the DTOs shared with the server)
  VisualStudio/
    Reqnroll.IdeSupport.VisualStudio.Extension     ← VS.Extensibility LSP client (VSIX)
    Reqnroll.IdeSupport.VisualStudio.VSSDKIntegration ← MEF classifications, analytics, VSSDK fallback
    Reqnroll.IdeSupport.VisualStudio.Wizards*      ← New Project / New Item wizards, welcome dialog
    Reqnroll.IdeSupport.VisualStudio.ItemTemplates,
    Reqnroll.IdeSupport.VisualStudio.ProjectTemplate ← VSIX template packaging
  VSCode/                                          ← TypeScript VS Code extension (npm project)
  Rider/                                           ← Kotlin IntelliJ Platform plugin (Gradle project)

tests/            ← unit tests, integration specs, and BDD spec projects mirroring src/
docs/             ← design docs (see below)
```

Each subproject's own README/CONTRIBUTING/XML doc comments explain its internals in more detail;
the [Architecture reference](docs/LSP-IDE-Support-Architecture.md) is the canonical map of how
everything fits together.

## Design documentation

| Document | Read it for… |
|---|---|
| [Overview](docs/LSP-IDE-Support-Overview.md) | Scope, goals/non-goals, high-level architecture, feature index, distribution and the legacy extension |
| [Architecture & Implementation Reference](docs/LSP-IDE-Support-Architecture.md) | Module design, server internals (workspace model, membership index, pipeline), per-IDE client details, cross-cutting concerns |
| [Feature Designs](docs/features/README.md) | One design document per feature area, each with flows, glossary, key classes and pitfalls |
| [Open Questions register](docs/LSP-IDE-Support-Open-Questions.md) | Open questions, accepted limitations and settled decisions — check here before assuming something is decided |

`docs/Archive/` holds superseded or fully-implemented design/plan documents kept for historical
reference — each doc's own status banner says whether it's active or archived-and-why.

## End-user documentation

The end-user documentation (installation, editing and navigation features, running scenarios,
troubleshooting and more) is published at
[docs.reqnroll.net](https://docs.reqnroll.net/latest/ide-support/). Its source lives in
[docs/site/ide-support/](docs/site/ide-support/), authored in MyST/Sphinx alongside the code that
implements the features it describes. To publish it, the manually run
[Publish docs](.github/workflows/publish-docs.yml) workflow copies it into
[reqnroll/Reqnroll](https://github.com/reqnroll/Reqnroll)'s `docs/ide-support/` — see
[docs/site/README.md](docs/site/README.md#publishing-to-docsreqnrollnet) for how.

## Building

There's no single top-level build for every project in this repo (the VS extension is
net481/VSSDK, the LSP server is net10.0 cross-platform, the VS Code extension is a separate
npm project, and the Rider plugin is a separate Kotlin/Gradle project) — build the piece you're
working on:

**LSP Server** (net10.0, cross-platform):
```sh
dotnet build src/LSP/Reqnroll.IdeSupport.LSP.Server/Reqnroll.IdeSupport.LSP.Server.csproj
```

**Visual Studio Extension** (net481, requires Visual Studio + the Extensibility/VSSDK workloads):
```sh
dotnet build src/VisualStudio/Reqnroll.IdeSupport.VisualStudio.Extension/Reqnroll.IdeSupport.VisualStudio.Extension.csproj
```
Building the Extension project also publishes the LSP server self-contained (win-x64) into the
VSIX under `LSPServer/` — rebuild the Extension after any server change to pick it up.

**VS Code Extension** (TypeScript):
```sh
cd src/VSCode
npm ci
npm run build:server   # publishes the LSP server for your host platform
npm run compile
```

**Rider Plugin** (Kotlin/IntelliJ Platform, requires a JDK 21 — see
[src/Rider/CONTRIBUTING.md](src/Rider/CONTRIBUTING.md) for the devcontainer alternative if you
can't install one locally):
```sh
cd src/Rider
./gradlew buildPlugin   # publishes the LSP server for the host RID, then produces build/distributions/*.zip
./gradlew runIde        # launches a sandboxed Rider instance with the plugin loaded
```
No local Rider install is required — the IntelliJ Platform Gradle plugin downloads the pinned
Rider SDK automatically on first build.

The .NET projects (LSP server, VS extension) can also be opened as one workspace via the
solution file [`Reqnroll.IdeSupport.slnx`](Reqnroll.IdeSupport.slnx) in an IDE that supports the
`.slnx` format (Visual Studio 2022 17.13+, VS Code with the C# Dev Kit). The VS Code extension
and Rider plugin are separate npm/Gradle projects and aren't part of that solution.

### Server logging and trace verbosity

The LSP server accepts three independent verbosity flags — `--log-level` (its own file logging),
`--protocol-log-level` (OmniSharp's internal diagnostics), and `--trace` (the LSP `$/logTrace`
protocol trace) — each defaulting to a quiet level when omitted. Each IDE's glue component sets
its own defaults for these (chattier in DEBUG builds); see
[src/LSP/CONTRIBUTING.md](src/LSP/CONTRIBUTING.md#server-logging-and-trace-verbosity) for the full
flag reference and [src/VisualStudio/CONTRIBUTING.md](src/VisualStudio/CONTRIBUTING.md) /
[src/VSCode/CONTRIBUTING.md](src/VSCode/CONTRIBUTING.md) for how each client wires them up.

See [CONTRIBUTING.md](CONTRIBUTING.md) and the area-specific contributor guides
([LSP Server](src/LSP/CONTRIBUTING.md), [Visual Studio extension](src/VisualStudio/CONTRIBUTING.md),
[VS Code extension](src/VSCode/CONTRIBUTING.md), [Rider plugin](src/Rider/CONTRIBUTING.md)) for
full development workflows, debugging, and test instructions.

## Testing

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

CI (`.github/workflows/ci.yml`, with LSP server tests split out into
`.github/workflows/test-lsp.yml`) is driven by a path-filter job, so it only builds/tests the
clients whose paths actually changed — a Rider-only Kotlin change, for example, doesn't also
rebuild the VS Code extension. On qualifying pushes/PRs it builds and tests the Visual Studio
extension, the VS Code extension and the Rider plugin (including its .NET backend), and publishes
the LSP server for all supported runtimes (win-x64, win-arm64, linux-x64, linux-arm64, osx-x64,
osx-arm64). The same workflow, run manually on `main` as a production release, publishes the three
extensions to their marketplaces — see the
[release run-book](docs/runbooks/marketplace-release.md). See the comment header at the top of
`ci.yml` for the full job dependency graph.

## Security note: opening untrusted projects

Step-binding discovery works by reflecting over your project's **compiled test assembly** in a
separate connector process (`reqnroll-ide-connector`). Reflecting over custom attributes
instantiates them, so a malicious assembly can run code from an attribute constructor during
discovery — with no test run and no explicit action from you. Discovery starts automatically when a
project loads and again whenever a DLL under `bin/` changes, so a prebuilt assembly in a freshly
cloned repository is enough to trigger it, even if you never build the project.

The connector runs as a separate OS process, but it is **not sandboxed**: it has your user's full
permissions. This is the same exposure as opening a solution containing an unaudited project or
NuGet package (MSBuild tasks and source generators are at least as powerful), and Reqnroll's own
runtime does the same reflection scan when tests run. Treat it the same way: **don't open
repositories you don't trust with these extensions active** (or open them with the extension
disabled). See [#251](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/251) for the
discussion and the mitigations considered.

## Telemetry and privacy

The extensions send anonymous usage data to help us improve them. [PRIVACY.md](PRIVACY.md) explains what is collected,
what is not, and how to turn it off.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[BSD 3-Clause](LICENSE.txt).
