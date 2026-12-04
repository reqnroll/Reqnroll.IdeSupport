# Contributing to the Reqnroll VS Code Extension

## Prerequisites

- [Node.js](https://nodejs.org/) 22 or later
- [.NET SDK](https://dotnet.microsoft.com/download) 10.0 or later (for server publish —
  matches the `net10.0` `TargetFramework` used across the solution's `.csproj` files)
- [VS Code](https://code.visualstudio.com/) 1.96 or later — **intentional minimum, not
  just "current version":** the first release with full `vscode-languageclient` v10
  compatibility (also enforced by `engines.vscode` in `package.json`). Don't lower it
  without checking that compatibility still holds.
- Recommended VS Code extensions: ESLint (`dbaeumer.vscode-eslint`), Prettier (`esbenp.prettier-vscode`)

> **Note:** `typescript` is intentionally capped at `^5.9.3` in `package.json` (not just
> "not yet bumped") — `typescript-eslint@8.65.0` declares a peer dependency of
> `typescript <6.1.0`, so installing a newer TypeScript breaks `npm install` with an
> `ERESOLVE` conflict until `typescript-eslint` adds support for it. The `^` range itself
> is what stops Dependabot from proposing a breaking bump; if Dependabot (or a manual
> bump) ever does try to move past `5.x`, check whether `typescript-eslint` supports it
> yet before accepting.

## Repository layout

```
src/VSCode/               ← this directory (TypeScript extension)
  src/
    extension.ts          ← entry point (activate / deactivate)
    lsp/
      projectManager.ts     ← reqnroll/projectLoaded notifications
      msbuildEvaluator.ts   ← dotnet msbuild property evaluation
      lspInspectorLogger.ts ← optional JSON-RPC file logger
    statusBar.ts          ← LSP server status bar item
    testOutcomes/         ← LSP-server outcome pipeline VS Code leg (#700/#702, opt-in)
    test/                 ← Mocha suite (runs in an Extension Development Host)
  syntaxes/               ← TextMate grammar (.tmLanguage.json)
  scripts/
    publish-server.sh      ← publishes the LSP server for one RID (default win-x64)
    publish-testlogger.sh  ← publishes the bundled TestLogger (no RID needed)
    publish-mtpreporter.sh ← publishes the bundled TestReporter.MTP (no RID needed)
    build-vsix.sh          ← packages the .vsix
    validate-semantic-token-scopes.mjs  ← CI validation
src/LSP/                  ← the shared LSP server (C#)
src/Core/Reqnroll.IdeSupport.TestLogger/      ← the bundled VSTest logger (C#, shared with VS/Rider)
src/Core/Reqnroll.IdeSupport.TestReporter.MTP/ ← the bundled MTP in-process reporter (C#, shared with VS/Rider)
```

## Activation events

`package.json`'s `activationEvents` includes `workspaceContains:**/*.feature` in addition to
the more obvious `onLanguage:gherkin`. This is intentional, not left over: the step-usage-count
CodeLens (`stepCodeLens.ts`) needs the LSP client and `ProjectManager` running as soon as a
`.cs` file with step-definition CodeLenses is opened — which can happen before the user ever
opens a `.feature` file (`onLanguage:gherkin` wouldn't have fired yet). `workspaceContains` lets
the extension activate as soon as the workspace is known to be a Reqnroll project, independent
of which file the user opens first. Don't remove it without checking that CodeLens still shows
up on a `.cs` file opened before any `.feature` file.

## Development workflow

### 1. Build the LSP server

The extension bundles the LSP server binary. For local development, publish it once:

```sh
cd src/VSCode
npm run build:server
```

This runs `scripts/publish-server.sh`, which publishes the server for `win-x64` into
`src/VSCode/server/win-x64/`. On another platform pass its RID, e.g.
`npm run build:server -- linux-x64` or `npm run build:server -- osx-arm64`.

### 1b. Build the TestLogger (opt-in feature, LSP-server outcome pipeline #700/#702)

Only needed if you're working on `src/testOutcomes/` or testing `reqnroll.testOutcomes.enabled`
(off by default — see that setting's own description, and `testOutcomesService.ts`'s doc comment
for why: it merges into the shared `dotnet.unitTests.runSettingsPath` setting C# Dev Kit reads,
not something namespaced under `reqnroll.*`). Skippable for everything else.

**Dependency on C# Dev Kit / the C# extension.** There is no hard dependency: `package.json` declares no
`extensionDependencies`, and no code calls the C# Dev Kit API or its `vscode.tests` controller. The one coupling
is this feature's use of the `dotnet.unitTests.runSettingsPath` configuration key, which `ms-dotnettools.csharp`
contributes (C# Dev Kit builds on that extension and reads the same key). Consequences worth knowing about:

* If the key is renamed, or the test run stops honouring it, outcomes silently stop arriving; nothing errors.
* Where the key isn't registered at all (C# extension disabled), `update()` throws "not a registered
  configuration"; the feature catches that and carries on without server-sourced outcomes.
* `mtpProjectDetection.ts` assumes Dev Kit drives Microsoft.Testing.Platform projects through its own testing-platform
  pipeline; if that changes, the symptom is the wrong logger path for MTP projects.
* Only unit tests (with the setting stubbed) cover this; no CI job exercises a real Dev Kit, so a Dev Kit change
  is not caught automatically. Re-check this section against the live setting when updating the Dev Kit version you test with.

```sh
cd src/VSCode
npm run build:testlogger
```

This runs `scripts/publish-testlogger.sh`, which publishes `Reqnroll.IdeSupport.TestLogger` into
`src/VSCode/testlogger/`. Unlike the server, there's no RID to choose — the logger targets
netstandard2.0 with no self-contained runtime, so one build serves every OS.

### 1c. Build the TestReporter.MTP (opt-in feature, LSP-server outcome pipeline, issue #715 phase 4)

Only needed if you're working on `src/testOutcomes/mtpEphemeralInjection.ts` or testing
`reqnroll.testOutcomes.enabled` against an MTP-mode (Microsoft.Testing.Platform) test project.
Same opt-in setting as the TestLogger above — skippable for everything else.

```sh
cd src/VSCode
npm run build:mtpreporter
```

This runs `scripts/publish-mtpreporter.sh`, which writes the reporter's *source bundle* (issue #741),
`Reqnroll.IdeSupport.TestReporter.MTP.targets` plus `ReporterSource/*.cs`, into `src/VSCode/mtpreporter/`
via the reporter project's `PublishReporterBundle` target. Like the TestLogger, there's no RID to choose,
and no reporter assembly ships. At activation the extension writes a project-local
`obj/<Project>.csproj.reqnroll-ide.targets` stub into each MTP-capable project, importing that
`.targets` file, which compiles the reporter into the project's own test assembly (see
`mtpProjectStubs.ts`'s doc comment). No environment variable and no global state is involved.

### 2. Install npm dependencies

```sh
cd src/VSCode
npm ci
```

### 3. Open in VS Code

Open the `src/VSCode` folder in VS Code. Press **F5** to launch the Extension Development Host with the extension loaded. A new VS Code window will open with the extension active.

### 4. Live TypeScript compilation

In a terminal:

```sh
cd src/VSCode
npm run watch
```

This keeps `out/` up to date as you edit `.ts` files, so the Extension Development Host picks up changes on reload (`Ctrl+R` in the dev host window).

### 5. Running tests

```sh
cd src/VSCode
npm run compile && npm test
```

`npm test` downloads VS Code (via `@vscode/test-electron`) and runs the full suite —
TextMate grammar, utility functions, and command/LSP integration tests — inside an Extension
Development Host.

### 6. Lint and format

```sh
cd src/VSCode
npm run lint
npm run format          # write (auto-fix)
npm run format:check    # check only (used in CI)
```

`npm ci`/`npm install` also installs a repo-root git `pre-commit` hook (via `husky` +
`lint-staged`, configured under `lint-staged` in `package.json`) that runs `prettier --write` on
staged `.ts` files automatically, so a formatting issue is fixed before it reaches CI. If you
ever need to skip it (e.g. a WIP commit), `HUSKY=0 git commit ...` disables it for that one
command.

`.prettierrc` sets `"endOfLine": "lf"`, so `.gitattributes` checks out `src/VSCode/**/*.ts` with
LF on every platform, whatever `core.autocrlf` says. Without that rule, Git for Windows' default
`core.autocrlf=true` would give CRLF working copies and `npm run format:check` would flag every
file. A clone made before that rule was added keeps its CRLF files until they are checked out
again. To refresh them, run this from the repo root. It overwrites the files under
`src/VSCode/src`, so commit or stash any changes there first:

```sh
git rm -r --cached -q src/VSCode/src
git restore --source=HEAD --staged --worktree src/VSCode/src
```

### 7. Packaging

```sh
cd src/VSCode
npm run build:vsix
```

This publishes the server for one RID (`win-x64` unless you pass another, e.g.
`npm run build:vsix -- linux-x64`) and packages the `.vsix` in one step. The `.vsix` CI builds
bundles all six RIDs (see [CI](#ci)).

The bundled LSP server is published `Release` by default (`publish-server.sh`'s configuration
argument defaults to `Release`) — quiet logging unless `reqnroll.trace.server` is raised, as
described below.

### Telemetry resource (dev vs prod)

`npm run compile` (and so `npm run build:vsix`, via `vscode:prepublish`) first runs
`scripts/generate-telemetry-environment.mjs`, which writes the git-ignored
`src/generated/telemetryEnvironment.ts`. The default is `dev`; for a release build set
`REQNROLL_TELEMETRY_ENV=prod` (e.g. `REQNROLL_TELEMETRY_ENV=prod npm run build:vsix`); the F5 Extension Development Host is always dev regardless. The
connection strings themselves are in `src/telemetryConnections.ts`; a prod build fails while the
prod string is a `TODO` placeholder. See the root [CONTRIBUTING.md](../../CONTRIBUTING.md#telemetry-dev-vs-prod-application-insights).

## Local install of a dev build

The `.vsix` from either packaging step above installs the same way a Marketplace release would,
just without publishing it:

```sh
cd src/VSCode
npm run build:vsix           # or: bash scripts/build-vsix.sh <rid>, for a non-host RID
code --install-extension Reqnroll.IdeSupport.VSCode.<version>.vsix
```

(`<version>` comes from `package.json`.) Or, from VS Code's UI: Extensions view → **...** menu →
**Install from VSIX...**, and pick the file from `src/VSCode/`.

This installs into your regular VS Code, not an Extension Development Host — reload/restart VS
Code to activate it, and uninstall from the Extensions view when you're done testing.

## Output channels

The extension writes to two Output panel channels, each with a distinct purpose:

- **Reqnroll** — the curated app-status channel (issue #661): extension activation, LSP client
  start/connect/stop, and each command's one-line result (mirroring the popup notification you
  also see). This is the one to check first for "is the extension doing something" — it also
  auto-reveals itself on a warning or worse, and `Reqnroll: Show Output Channel` opens it
  directly. Also teed to `reqnroll-vscode-app-<yyyyMMdd>-<pid>.log`.
- **Reqnroll LSP** — `vscode-languageclient`'s own general client channel: connection-level
  diagnostics. Also teed to `reqnroll-vscode-ext-<yyyyMMdd>-<pid>.log`.

The per-message JSON-RPC wire trace (used to exist as a visible "Reqnroll LSP Trace" Output
pane) was removed in issue #792 — the log file is the only trace artifact now.

## LSP tracing

To see raw JSON-RPC traffic, set `reqnroll.trace.server` to `"verbose"` in
VS Code Settings. A timestamped trace file is written to
`%LOCALAPPDATA%\Reqnroll\logs\` (Windows) or
`~/.local/share/Reqnroll/logs/` (macOS/Linux):
`reqnroll-vscode-inspector-<timestamp>.log`.

There is no visible Output panel for the wire trace — the log file is the
intended artifact for debugging and support (issue #792).

Unlike the Visual Studio extension, VS Code doesn't spawn the server with `--trace` — the
wire-level trace and the server's log verbosity are driven by two separate settings:

- The wire-level trace (`InitializeParams.Trace` at startup, `$/setTrace` on later changes) is
  handled entirely by `vscode-languageclient` itself, via the `LogOutputChannel` returned from
  `createTraceChannel()` (`src/lsp/lspInspectorLogger.ts`) — `reqnroll.trace.server` `off` maps to
  `vscode.LogLevel.Off` (client sends `trace: "off"`), anything else to `vscode.LogLevel.Trace`
  (client sends `trace: "messages"`/`"verbose"` matching the setting). No `--trace` CLI flag is
  involved.
- `traceServerToLogLevel()` (same file) maps `reqnroll.trace.server` onto the server's
  `--log-level` CLI argument passed in `extension.ts` (`off` → `Warning`, `messages` → `Info`,
  `verbose` → `Verbose`), so the same lever also controls the server's own file/protocol log
  verbosity.
- The separate `reqnroll.protocolLogLevel` setting (`Off`/`Error`/`Warning`/`Info`/`Verbose`,
  default `Warning`) maps onto the server's `--protocol-log-level` CLI argument via
  `protocolLogLevelToArg()` (same file), giving VS Code users the independent dial for
  OmniSharp's own internal protocol diagnostics (request dispatch, DryIoc, JSON-RPC plumbing)
  that the VS extension's `--protocol-log-level` already provides (issue #665).

Changing either setting requires a window reload to take effect on the already-running server
(the `--log-level`/`--protocol-log-level` they map to are fixed at process launch).

Since `reqnroll.trace.server` is the one setting driving the server's `--log-level`, it also
decides whether the out-of-process **Connector** (the child process that runs reflection-based
binding discovery) persists its own log file for a routine, successful run — there's no separate
VS Code setting for it. At `messages` or `verbose` (→ `--log-level Info`/`Verbose`) every discovery
run writes its own `reqnroll-lsp-connector-<date>-<pid>.log` alongside the server's file; at the
default `off` (→ `Warning`) no Connector log is written at all unless a discovery run actually
fails. See
[../LSP/CONTRIBUTING.md](../LSP/CONTRIBUTING.md#connector-logging-buffered-and-gated-by---log-level-not-a-separate-switch)
for the full mechanism.

**The log file is the only place to look.** `FileLspTraceChannel` (in `lspInspectorLogger.ts`) is a
file-only `LogOutputChannel` passed to `vscode-languageclient` as its `traceOutputChannel` — the
client's sole trace hook, and one that requires that type. Its display members are deliberate
no-ops, so no Output panel exists for the wire trace (removed in issue #792).

## CI

The GitHub Actions workflow [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) runs its VS Code jobs (`build-vscode-extension`, `tsc-only`) whenever a push or PR touches VS Code, Core, or LSP paths. It:

1. Publishes the server for all six RIDs in parallel
2. Compiles TypeScript, lints, format-checks, and validates semantic token scopes
3. Packages the `.vsix`
