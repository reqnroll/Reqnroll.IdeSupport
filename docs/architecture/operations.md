# Operations: Build, Versioning, Logging and Lifecycle

**Status:** Implemented. Describes the system as it is; verify against `.github/workflows` and the logging code.
**Audience:** Maintainers working on CI, packaging, diagnostics and logs, configuration inputs, or server lifetime.

## 1. Purpose and scope

The operational surface of the product: what configuration it reads, how it is built and packaged, how versions are
assigned, what it logs and where, how it fails, and how long the server lives. Telemetry is in
[telemetry.md](telemetry.md); performance in [performance.md](performance.md).

## 2. Overview

```mermaid
flowchart LR
    subgraph CI[".github/workflows"]
        CIY["ci.yml<br/>(changes gate, per-client jobs)"]
        TL["test-lsp.yml<br/>(reusable)"]
        MTP["mtp-reporter-latest.yml<br/>(weekly)"]
    end
    SRV["Server, self-contained × 6 RIDs"]
    VSIX["Visual Studio VSIX"]
    VSC["VS Code .vsix"]
    RD["Rider .zip"]

    CIY --> TL --> SRV
    SRV --> VSIX & VSC & RD
    CIY --> VSIX & VSC & RD
```

## 3. Flows

```mermaid
sequenceDiagram
    participant D as Developer / PR
    participant C as ci.yml
    participant L as test-lsp.yml
    participant J as per-client jobs

    D->>C: push to main / PR / dispatch (path-filtered)
    C->>C: changes job decides which clients to build
    C->>L: lsp job: build server for 6 RIDs, run Core/Server tests and specs
    L-->>C: server artifacts
    C->>J: build-vs-extension → test → publish-vsix
    C->>J: build-vscode-extension / tsc-only
    C->>J: build-rider-plugin → test-rider-plugin → publish-rider-plugin
    J-->>D: package artifacts
    opt release run (manual, main, deploy_packages + is_production_release)
        C->>J: release-vs / release-vscode / release-rider (after approval)
        C->>C: release-finish: tag, GitHub release, changelog roll + version bump pushed to main
    end
```

## 4. Glossary

| Term | Meaning here |
|---|---|
| **RID** | Runtime identifier of a server build (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`). |
| **Inspector log** | A client-side JSON-RPC trace in lsp-viewer format. |
| **Application directory** | The Reqnroll folder for logs and persisted state (`%LOCALAPPDATA%\Reqnroll` on Windows). |
| **Log level** | `Off`, `Error`, `Warning`, `Info`, `Verbose` (there is no `Debug`). |
| **Preview** | The release designation; no breaking-change-free guarantee between Preview releases. |

## 5. Key classes and files

| Item | Location | Responsibility |
|---|---|---|
| `ci.yml`, `test-lsp.yml`, `mtp-reporter-latest.yml` | `.github/workflows` | CI orchestration, server build and tests, weekly check of the MTP reporter against the latest Microsoft.Testing.Platform and MSTest. |
| `ReqnrollLogPaths`, `SynchronousFileLogger`, `IdeSupportDebugLogger` | `src/Core/…Common/Logging` | Log folder, naming, 10-day pruning, debug logger. |
| `LspInspectorLogger`, `lspInspectorLogger.ts` | VS Extension, VS Code | Client-side inspector traces. |
| `LspServerConnectionService.ServerArguments`, `ReqnrollLspServerDescriptor.resolveLogLevel` | VS, Rider | Default log level per client. |
| Configuration loader | `src/Core/…Common/Configuration` | `reqnroll.json` and `.editorconfig` loading. |

## 6. Behaviour and contracts

### 6.1 Configuration inputs

- `reqnroll.json`: test framework, discovery settings, Gherkin language, and flags such as
  `ide.reqnroll.isReqnrollProject` and `ide.traceability.tagLinks`.
- `.editorconfig`: for `.feature` files the server reads `indent_size`, `indent_style` and `end_of_line`.
- IDE settings and environment: server path overrides for development (for example `REQNROLL_GHERKIN_SERVER_PATH`
  for Rider), trace levels, and the kill switches documented with the features that have them. Which channel an IDE
  setting uses to reach the server, and why, is in [ide-clients.md](ide-clients.md), section 7.

### 6.2 CI and packaging

Two workflows carry the build: `ci.yml` (push to `main`, PRs, manual dispatch; path-filtered to the source and test trees;
a `changes` job gates the per-client jobs) and the reusable `test-lsp.yml` (builds the server self-contained for all six
RIDs and runs `LSP.Core.Tests`, `LSP.Server.Tests`, `LSP.Server.Specs`). The per-client jobs are inside `ci.yml`, not
separate workflows. `publish-vsix` and `publish-rider-plugin` upload the package as a CI artifact; only a release run
publishes to the marketplaces (section 6.7). The server tests run on Windows runners and the six server builds are
cross-published from a Linux runner, which the LSP separation from IDE-specific code makes possible.
The VS Code job downloads all six server artifacts and runs `vsce package`; the Rider job takes them through
`-PlspServerBuildDir`. A manual run builds and tests every client, whatever changed.

Neither Microsoft marketplace requires a code-signed package: the Visual Studio Marketplace scans each upload, and the
VS Code Marketplace signs extensions itself. JetBrains Marketplace signs every plugin it serves; the Rider plugin is not
author-signed, so Rider warns about an unsigned author at install. The bundled server binaries are not
Authenticode-signed.

### 6.3 Versioning

The server and all three clients share one version and release together, so each extension bundles only the server it
was tested against. CI stamps versions as `<main version>.<run number>`. The server targets `net10.0` and follows the
current .NET on a cadence aligned with Reqnroll's runtime; clients are unaffected because they launch the binary. Breaking
`reqnroll.json` schema changes need a migration guide and tolerant loading across a transition of at least one major
version. The server declares capabilities at `initialize` and must not send messages for capabilities a client did not
advertise; OmniSharp handles standard negotiation.

### 6.4 Logging

The server uses `ILogger`, routing entries to `window/logMessage` (shown in each client's `Reqnroll` output channel) and,
in addition, to a local file sink. Every file shares one canonical UTC-timestamped preamble.

| Log | Name | Notes |
|---|---|---|
| Server | `reqnroll-<ide>-<role>-[debug-]<yyyyMMdd>-<pid>.log` | Under the application directory's `logs` folder; pruned after 10 days. |
| Client inspector | `reqnroll-<ide>-inspector-<datetime>.log` | Written when tracing is enabled; format compatible with lsp-viewer. |
| Connector | `reqnroll-lsp-connector-<date>-<pid>.log` | Buffered in memory and flushed only on a discovery error, or at `Info`/`Verbose`. |

Default levels: an installed client passes `--log-level Warning`; development configurations raise it to `Verbose`
(Rider only when started through `runIde`; for Visual Studio setting `REQNROLLVS_DEBUG=1` also forces Verbose). Each client
exposes a trace-level setting (for example VS Code's `reqnroll.trace.server`) that maps onto it. `window/showMessage`
is for alerts needing immediate attention (Connector crash, missing .NET runtime). Users reporting bugs are directed to
the GitHub tracker with the `Reqnroll` output channel and, for protocol problems, an inspector trace.

### 6.5 Errors and resilience

- Parser exception: store an empty AST with one parse-error diagnostic; return an empty token list; the buffer is never
  partially updated.
- Connector failure: keep the last valid registry, log, warn, never clear it.
- Server exit: each client's framework restart policy applies; clients re-push their own state after a restart.
- Cancellation: stores are atomic, so cancellation cannot leave inconsistent state.

### 6.6 Server lifecycle

A single server instance serves all open workspace folders (multi-root). It ends when the IDE workspace closes. Launch
timing differs: **Visual Studio** eagerly at extension load; **Rider** at project startup through `postStartupActivity`;
**VS Code** lazily on a matching activation event (`onLanguage:reqnroll`) or earlier when
`workspaceContains:**/*.feature`.

### 6.7 Releasing

A release is a manual run of `ci.yml` on `main` with `deploy_packages` and `is_production_release` both set (the inputs
reqnroll/Reqnroll uses). One input without the other, or a branch other than `main`, fails the run at once: the Visual
Studio Marketplace has no pre-release channel. The `release_stores` input (`all`, `visualstudio`, `vscode`, `rider`)
narrows the publish jobs to one marketplace, to repeat a store that failed; a run that does not publish to all three
never tags or writes to `main`. A release run:

1. **Picks the version** in the `changes` job (`tools/Versioning/Versioning.psm1`): `ReqnrollIdeSupportMainVersion` from
   `build/Version.props`, unless the release is made in a later year than that version's, which makes it the new
   year's first release, `<year>.1` (for example `2027.1` in January 2027 after `2026.3` was released). Every package,
   and the server they bundle, carries `<that version>.<run number>`; the .NET builds get it through
   `-p:ReqnrollIdeSupportMainVersion`.
2. **Rolls the changelog** in the `changes` job (`tools/Changelog.ps1 Release`): `## [Unreleased]` becomes
   `## [<main version>] - <date>` under a new empty `[Unreleased]`, with a compare link to the tag
   `v<main version>.<run number>`. It fails when `[Unreleased]` is empty, when the version is already listed or when
   the file breaks the format. The result is the `release-changelog` artifact; the repository is not changed yet.
3. **Builds and tests every client** with `prod` telemetry. Each build job copies the rolled changelog over
   `CHANGELOG.md` first, so the VSIX `CHANGELOG.txt`, the VS Code `CHANGELOG.md` and Rider's change notes carry the
   release's heading.
4. **Publishes** in three parallel jobs, which wait in the `production_environment` environment for a release
   manager's approval (one approval releases all three):
   - `release-vs`: `VsixPublisher.exe publish` with the extension's `publishManifest.json`. The job gets the Marketplace
     credential itself (`tools/MarketplaceOidc`, the exchange `vsce` makes) and passes it as the tool's token, because
     the tool's own `-oidc` sends the exchange without an `api-version` and the Marketplace refuses it. Go back to `-oidc`
     once a `VsixPublisher.exe` on the runner publishes with it. The job runs a pinned `VsixPublisher.exe`, not the one in the
     runner's Visual Studio: `Microsoft.VSSDK.BuildTools` 18.11.1098 from nuget.org, checked against a SHA-512 pinned in
     `tools/VsixPublisher`, because `VsixPublisher.exe` 18.12.1583 and the 18.12.1606 package cannot authenticate
     (they reference a `Microsoft.Identity.Client` version they do not ship and have no binding redirect). The
     `VsixPublisher check` workflow (`vsix-publisher-check.yml`) runs the pinned tool with an invalid token and a
     placeholder package, on changes to this tooling, on demand and weekly: it fails if the tool cannot authenticate
     or cannot parse a vsixmanifest.
   - `release-vs-preflight` runs the same check at the start of the run, before the packages are built, and cancels the
     run when it fails, so a release that cannot publish to Visual Studio stops before anything is approved or
     published. `release-vs` needs it. It cannot check the Marketplace credential, which is issued only inside
     `production_environment`.
   - `release-vscode`: `vsce publish --oidc --skip-duplicate`, with the `vsce` from `src/VSCode`'s lockfile.
   - `release-rider`: the JetBrains Marketplace upload API with the `JETBRAINS_MARKETPLACE_TOKEN` secret.

   The Visual Studio and VS Code jobs hold no secret: they use trusted publishing (OIDC, `id-token: write`), which
   works only because a policy on the `Reqnroll` Marketplace publisher names this repository, `ci.yml` and
   `production_environment`. Each skips a version its Marketplace already lists, so "Re-run failed jobs" is safe, and
   then waits up to 30 minutes for the Marketplace to list the new version (`tools/Test-MarketplaceVersion.ps1`).
   JetBrains reviews an update before it is public and its API does not list one under review, so `release-rider`
   checks only the upload's response.
5. **Finishes** in `release-finish`, once all three succeeded (it asks for approval too, since it uses an environment
   secret): tags `v<build version>` on the commit the run built, creates the GitHub release with the three packages and
   the version's changelog section, and pushes one commit to `main` with the rolled `CHANGELOG.md` and the version
   after the released one (`2026.3` → `2026.4`, `2027.1` → `2027.2`) in `build/Version.props` and
   `src/VSCode/package.json`/`package-lock.json`.
   The push uses a token of the "Reqnroll IdeSupport Release" GitHub App, which `main`'s protection lets through.
   It is not forced: when `main` moved during the run, it is refused, and the roll and bump are made by hand. Don't merge pull
   requests during a release run.

The step-by-step procedures are two run-books. The [setup run-book](../runbooks/marketplace-setup.md) covers the one-time
work outside CI: the `production_environment` environment, the trusted publishing policy on the `Reqnroll` Marketplace
publisher, the `JETBRAINS_MARKETPLACE_TOKEN` secret, and the release GitHub App with its `RELEASE_APP_CLIENT_ID` variable
and `RELEASE_APP_PRIVATE_KEY` secret. The [release run-book](../runbooks/marketplace-release.md) covers a release, with
what to do when a job fails.

A version left in `build/Version.props` from the year before (`2026.4` after the last 2026 release) is never released
under that number: the year's first release replaces it with `<year>.1`.

## 7. Pitfalls and design decisions

1. **Build the VS extension from a short path.** Deep worktree paths break IDE builds with misleading errors.
2. **Share one version.** Per-client versions would let a client meet a server it was not tested against.
3. **Rider's Marketplace plugin ID must avoid the substring "rider"**; the Plugin Verifier rejects it.
4. **Verbose by default for developers only.** Installed clients default to Warning to keep logs small.
5. **Do not treat `publish-*` job names as publication.** They only upload artifacts; the `release-*` jobs publish.

## 8. Known limitations

- The Rider plugin and the bundled server binaries are not signed by us (section 6.2).
- JetBrains Marketplace approval of a release is followed by hand on the plugin's page.
- No automated end-to-end suite against real IDE instances; it is required before the Preview label is lifted.

## 9. Testing

| Layer | Where |
|---|---|
| Logging, log paths, pruning | `tests/Core/Reqnroll.IdeSupport.Common.Tests`, `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Logging` |
| Workflows | Run on CI; the MTP reporter check runs weekly |
