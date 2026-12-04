# Reqnroll Rider Plugin

Kotlin-only IntelliJ Platform plugin that runs the Reqnroll.IdeSupport LSP server inside
Rider. It registers a `.feature` file type/language and an `LspServerSupportProvider`
(`src/main/kotlin/com/reqnroll/ide/rider/lsp`) — there is no ReSharper-SDK/.NET-backend
half; the IntelliJ Platform's built-in `com.intellij.platform.lsp.api` framework talks to
the server directly over stdio.

Beyond what that generic framework wires up automatically (semantic token coloring, go to
definition, code actions), a few LSP features have no rendering-side consumer in Rider's
platform at all (confirmed by decompiling — only capability-name bookkeeping exists for
`textDocument/codeLens` and `textDocument/inlayHint`), so this plugin calls those requests
directly (`ReqnrollRequestSender`) and renders through IntelliJ's own native extension
points instead: a `CodeVisionProvider` (step-usage-count lenses in `.cs` files) and, for
`.feature` files, a hand-managed `Editor.inlayModel` (`ReqnrollFeatureInlayHintsController`)
rather than the declarative `InlayHintsProvider` framework — that framework dispatches by PSI
language, but `.feature` files have no `ParserDefinition` registered (confirmed live: a
declarative provider registered for it was silently never invoked; see that class's doc
comment for the full story). Two custom `AnAction`s (Find Unused Step Definitions, Find Step
Usages — `com/reqnroll/ide/rider/actions`) surface the equivalent custom `reqnroll/*` requests
that have no standard-LSP client hook at all.

## First-time setup

The Gradle wrapper (`gradlew`, `gradlew.bat`, `gradle/wrapper/`) is committed and
Dependabot-managed — see `distributionUrl` in `gradle/wrapper/gradle-wrapper.properties`
for the exact version currently pinned, rather than trusting a number here, since
Dependabot bumps it independently of this file. Just use `./gradlew` directly, no
bootstrap step needed, on either track below.

If the wrapper ever needs regenerating by hand (rare — Dependabot normally does this),
do it from a machine/container with a system `gradle` preinstalled for exactly that:
`gradle wrapper --gradle-version <version>`. **Don't** use that system `gradle` for
anything else — a system Gradle install can be materially ahead of what
`build.gradle.kts` is written against. (Historical incident, 2026-07: Gradle 9's
`Project.exec()`/Kotlin-DSL changes broke this script when CI briefly evaluated it
under a system Gradle a full major version ahead of the then-committed wrapper — the
wrapper has since been bumped past that point by Dependabot, but the lesson about not
mixing a system `gradle` with the wrapper still holds regardless of which versions are
current.)

There are two tracks, depending on what's already on your machine — pick one:

- **Native toolchain (recommended if you can install a JDK)** — this is what CI already
  uses (`ubuntu-latest` + `actions/setup-java`), so it's the better-trodden, faster path
  if it's available to you:
  - JDK 21 on `PATH` (or `JAVA_HOME` pointing at one) — matches `kotlin { jvmToolchain(21) }`.
  - `dotnet` SDK on `PATH`, for `publishServer` (see "Bundling the LSP server" below) and
    `compileBackend` (see "Rider backend module" below).
  - **No local Rider install needed even here** — the IntelliJ Platform Gradle plugin
    downloads the one Rider release the build targets (`riderSdkVersion` in `gradle.properties`)
    into `~/.gradle/caches` automatically on first `runIde`/build. Compile, tests, `runIde` and
    `verifyPlugin` all use that same download. Large (a few GB), one-time per release, needs
    network access.
  - `./gradlew runIde` then launches a sandboxed Rider window directly on your desktop —
    no container, no X11 forwarding, no bind-mount indirection.
- **Devcontainer** — for a constrained workstation without permission or disk space to
  install a JDK/Rider SDK locally (e.g. a locked-down corporate Windows machine). Slower
  and more indirect (WSLg X11 forwarding, cross-host server publishing), but needs
  nothing installed on the host beyond Docker/VS Code Dev Containers. See "Manual
  verification — devcontainer" below for the full setup.

## Build / run

```
./gradlew buildPlugin   # produces build/distributions/*.zip
./gradlew runIde         # launches a sandboxed Rider instance with the plugin loaded
```

If `src/Rider` is open as the VS Code workspace folder, `.vscode/tasks.json` wraps
`./gradlew runIde` as the default build task (Ctrl+Shift+B / Cmd+Shift+B).

### Telemetry resource (dev vs prod)

The Gradle task `generateTelemetryBuildConfig` (a dependency of Kotlin compilation) writes
`TelemetryBuildConfig.ENVIRONMENT`, which picks the dev or prod values in
`TelemetryConnections.kt`. The default is `dev`; for a release build pass `-PtelemetryEnv=prod` or
set `REQNROLL_TELEMETRY_ENV=prod` (e.g. `./gradlew buildPlugin -PtelemetryEnv=prod`); `runIde` is always dev regardless. A prod build
fails while a `PROD_` value is a `TODO` placeholder. See the root
[CONTRIBUTING.md](../../CONTRIBUTING.md#telemetry-dev-vs-prod-application-insights).

### Debugging from VS Code

Gradle launches the sandbox in its own separate JVM/Rider process, so plain `runIde`
gives VS Code nothing to attach to. To get a real debug target instead of reasoning from
logs (see "Logging" below) or a temporary `Thread.sleep`:

1. Run the **`Gradle: runIde (debug)`** task (Terminal → Run Task…, or
   `Ctrl+Shift+P` → "Tasks: Run Task"). It's the same as the default task but adds
   Gradle's standard `--debug-jvm` flag, which suspends the sandbox's JVM on debug port
   5005 until a debugger connects.
2. Wait for the terminal to print `Listening for transport dt_socket at address: 5005`.
3. Press **F5** — the **Attach to Rider sandbox** launch configuration
   (`.vscode/launch.json`, type `java`, request `attach`, port 5005) connects and the
   suspended sandbox resumes. Set breakpoints in `.kt` source before or after attaching;
   both work once connected.

Requires a Java debugger extension — `vscjava.vscode-java-debug`, included in the
devcontainer's `customizations.vscode.extensions` (rebuild the container after pulling
this change to pick it up); install it manually if you're on the native toolchain track
and don't already have one.

`vscode-java-debug` + `fwcd.kotlin` isn't an officially supported combination for Kotlin
specifically (as opposed to Java) breakpoints — if a breakpoint in a `.kt` file doesn't
bind or hit reliably, fall back to `ReqnrollDebugLogger`'s file logging instead.

## Bundling the LSP server

`ReqnrollServerPathResolver` expects the published server under
`server/<rid>/Reqnroll.IdeSupport.LSP.Server[.exe]` inside the plugin's own install
directory, for whichever RID matches the OS Rider is actually running on — so a real
distributable build needs every supported RID bundled at once, mirroring the layout
`src/VSCode`'s build produces (one universal, OS-detecting package).

There are two ways to populate `server/<rid>/`, both wired up in `build.gradle.kts`:

- **Local dev** — the `publishServer` task runs `dotnet publish` on
  `src/LSP/Reqnroll.IdeSupport.LSP.Server` for the host RID (override with
  `-PserverRid=<rid>`, e.g. `linux-x64`/`osx-arm64`) into `server/<rid>/` here
  (gitignored, like `src/VSCode/server`). `prepareSandbox` depends on it, so this is
  automatic:

  ```
  ./gradlew runIde                              # bundles the host RID only
  ./gradlew buildPlugin -PserverRid=linux-x64   # cross-publish a different single RID
  ```

  Requires the .NET SDK (`dotnet`) on `PATH`. On the native toolchain track this is
  normally already there if you do any .NET development. The devcontainer *does* now
  have one on `PATH` too (added for an unrelated reason — see "Manual verification —
  devcontainer" below for the full story), but the recommended devcontainer flow still
  publishes from the Windows host and points Gradle at the result instead, to stay
  identical to what CI does; see that section before assuming you can skip straight to
  `./gradlew runIde` in the container without it.

  `runIde` specifically publishes with `--configuration Debug` (detected from
  `gradle.startParameter.taskNames`); `buildPlugin`/CI publish `Release`. `runIde`'s
  sandboxed IDE process also gets a `reqnroll.devSandbox=true` system property, which
  `ReqnrollLspServerDescriptor` reads to launch the server with `--log-level Verbose`
  instead of the `Warning` a real installed plugin uses — so local dev gets a Debug
  server build and full diagnostic logging with zero manual configuration.

- **CI** (see `.github/workflows/ci.yml`'s `build-rider-plugin` job) — passes
  `-PlspServerBuildDir=<dir>`, where `<dir>` contains a `win-x64/`, `win-arm64/`, `linux-x64/`,
  `linux-arm64/`, `osx-x64/`, `osx-arm64/` subdirectory (populated from the `server-<rid>` artifacts
  `test-lsp.yml` already built and tested). `publishServer` is skipped entirely in this
  mode — Gradle never needs `dotnet` on the CI runner — and `prepareSandbox` bundles
  every RID found under `<dir>` instead of just one.

## Bundling the TestLogger

`ReqnrollTestLoggerPathResolver` expects the published logger under
`testlogger/Reqnroll.IdeSupport.TestLogger.dll` inside the plugin's own install
directory (LSP-server outcome pipeline, #700/#702 — `RunTestRunner` points the bundled
VSTest logger at the LSP server via `--test-adapter-path`/`--logger` so per-row Scenario
Outline outcomes and failed-step detail are available on the Run lens, the same
mechanism the Visual Studio extension uses). Unlike the server above, there's no
per-RID layout to manage: the logger targets netstandard2.0 with no self-contained
runtime, so one framework-dependent publish serves every OS Rider itself runs on.

Same two ways to populate `testlogger/`, mirroring the server's mechanism exactly:

- **Local dev** — the `publishTestLogger` task runs `dotnet publish` on
  `src/Core/Reqnroll.IdeSupport.TestLogger` into `testlogger/` here (gitignored).
  `prepareSandbox` depends on it automatically, so plain `./gradlew runIde`/`buildPlugin`
  bundles it with no extra flags. Requires `dotnet` on `PATH` — same caveat as
  `publishServer` above.
- **CI** — passes `-PlspTestLoggerBuildDir=<dir>`, where `<dir>` contains the published
  logger directly (no RID subdirectories, unlike `-PlspServerBuildDir`). Skips
  `publishTestLogger` entirely.

A missing/unbundled logger isn't fatal — `RunTestRunner` falls back to its pre-#700
TRX-parsed result (coarser: one pass/fail bit, no per-row detail) exactly as if the LSP
server itself weren't running.

**Known limitation — Unit Tests tool window runs don't reach the pipeline.** The logger
is only injected into the plugin's *own* `dotnet test` shell-out (the Run lens). A run
started from Rider's native Unit Tests tool window / test gutter icons goes through
JetBrains' proprietary `ReSharperTestRunner` host (`dotnet exec … ReSharperTestRunner.dll
connect --port …`, strategy `MsTestTestRunnerRunStrategy` for MSTest), whose RunSettings
carry only `ResultsDirectory`/`SolutionDirectory` — no `TestAdaptersPaths`, no
`LoggerRunSettings` — and which never loads VSTest `ITestLogger` extensions at all. So
those runs produce no `reqnroll/testOutcomes/registerRun`, no TCP connection to the
server, and the Run lens glyph doesn't update after them. This is by construction, not a
misconfiguration: the Kotlin-only plugin has no hook into Rider's unit-test session
pipeline (the Visual Studio extension's `IRunSettingsService` injection has no Rider
equivalent). Feeding native runs into the lens would need a different mechanism — a
ReSharper-backend plugin part subscribing to unit-test results, or the frontend
`RdUnitTestHost` protocol — and is out of scope for #700/#702. To confirm which path a run
took, look in the sandbox's `log/UnitTestLogs/Sessions/*.log` (UTF-16; `iconv -f UTF-16`)
for the `Starting process:` line, and in the LSP server log for `registerRun`.

## Rider backend module (`.feature` breakpoints)

Rider only lets you set a breakpoint on a file its .NET backend knows. `dotnet/Reqnroll.IdeSupport.Rider.Backend`
is a small `net472` module, loaded by Rider's backend process, that gives `.feature` files a stub language and
a line-breakpoint provider. It parses no Gherkin; the language server does all of that. The design and the
reasoning behind it are in [docs/Archive/Rider-Feature-Breakpoints-Plan.md](../../docs/Archive/Rider-Feature-Breakpoints-Plan.md).

- Every build bundles it: `buildPlugin` and `runIde` build it (`compileBackend`) and copy the DLLs into the
  plugin's `dotnet/` folder. It needs the .NET SDK, and NuGet restores the `JetBrains.Rider.SDK` package. `test`
  leaves it out of the test sandbox, since the Kotlin tests run no ReSharper backend.
- The whole plugin targets one Rider release, `riderSdkVersion` in `gradle.properties` (override with
  `-PriderSdkVersion=<version>`): the Kotlin code compiles and tests against it, `verifyPlugin` checks only it, the
  module is compiled against its SDK, and the plugin's range is that release alone (2026.3.0.2 -> 263 .. 263.*).
  Keep the default in `dotnet/Directory.Build.props` the same.
- `-PbackendBuildDir=<dir>` bundles an already-built module from `<dir>` instead of running `dotnet build`, the
  same way `-PlspServerBuildDir` does for the server. CI's `build-rider-backend` job builds it and runs its unit
  tests, and `build-rider-plugin` bundles the result this way.
- Unit tests for the SDK-free logic: `dotnet test dotnet/Reqnroll.IdeSupport.Rider.Backend.Tests`.
- The `rider.debuggerSupportPolicy` registration in `plugin.xml` is for the `Gherkin` language, which is the PSI
  language of `.feature` files now that the file type has a `ParserDefinition`. Rider's breakpoint check keys on
  that language.

## Local install of a dev build

`runIde` (above) launches a disposable sandboxed Rider instance — it doesn't touch your regular
Rider install. To install a build into your **regular** Rider instead:

```
cd src/Rider
./gradlew buildPlugin
```

This publishes the bundled LSP server and TestLogger, both `Release` (see "Bundling the LSP server"/
"Bundling the TestLogger" above — `buildPlugin` always uses `Release`, unlike `runIde`'s `Debug`/
`Verbose` build), the server for the host RID only, and produces
`build/distributions/reqnroll-ide-support-rider-<version>.zip` (CI publishes it as `Reqnroll.IdeSupport.Rider.<version>.zip`) (`<version>` from `gradle.properties`).
Cross-publish other server RIDs with `-PserverRid=<rid>` (e.g. `linux-x64`, `osx-arm64`) first if you
need the plugin to run on a different OS than the one you built it on — the TestLogger needs no such
step, since one build already covers every OS.

In Rider: **Settings → Plugins → ⚙ (gear icon) → Install Plugin from Disk...**, pick the `.zip`, and
restart when prompted. Uninstall from the same Plugins page when you're done testing.

## Manual verification

### Native toolchain

If you have JDK 21 and `dotnet` on `PATH` (see "First-time setup" above), this is just:

```
cd src/Rider
./gradlew runIde
```

A sandboxed Rider window appears directly on your desktop — no container, no X11
forwarding, first run downloads the Rider platform SDK (large, one-time). Skip straight
to "What to check" below.

### Devcontainer (no local JDK/Rider install)

This is the fallback for a constrained workstation — it runs Rider
headless-from-the-container's-perspective, displayed on the host desktop over WSLg's X11
forwarding (`DISPLAY=:0`).

**Correction to an earlier version of this section:** the container *does* now include a
.NET SDK (`docker/dev.Dockerfile` installs channels 10.0 and 8.0) — but only so two things
unrelated to Gradle's own build work inside a running sandbox: `RunTestRunner`'s own
`dotnet test` shell-out for the Run lens (issue #262), and Rider's backend restoring a
bind-mounted host `.sln` opened for manual testing (see "Testing against a real host
solution" below). Publishing the server/logger for **Gradle to bundle into the plugin**
still deliberately goes through the same external-build-dir mechanism CI uses (publish
once from the Windows host, point Gradle at the result) rather than letting
`publishServer`/`publishTestLogger` invoke the container's own `dotnet` directly — keeping
the two `dotnet` usages (the plugin's own bundled build tooling vs. the sandboxed IDE's
live test-running feature) cleanly separate. (Confirmed live, 2026-09-18: running
`publishServer`/`publishTestLogger` directly inside the container with the external-dir
env vars unset does actually work now — real `dotnet restore`/`publish`, real output — so
this split is a deliberate choice to keep matching CI's flow exactly, not a hard
technical requirement anymore. If you don't need that parity, publishing directly inside
the container instead of round-tripping through the Windows host is a legitimate
shortcut; the steps below describe the still-recommended, CI-identical path.)

1. **Rebuild the container** in VS Code (`Dev Containers: Rebuild and Reopen in
   Container`) after any `docker/dev.Dockerfile` change. The image needs
   `libxext6`/`libxrender1`/`libxtst6`/`libxi6`/`libxrandr2` for the JetBrains
   Runtime's AWT/Swing toolkit to initialize at all — without them `runIde` fails
   immediately with `UnsatisfiedLinkError: libXext.so.6: cannot open shared object
   file` before a window ever appears. It also needs `libicu-dev`/`libssl-dev`/
   `zlib1g` for Rider's own .NET (CoreCLR) backend process — separate from anything
   our plugin does, Rider always spawns one alongside the JVM frontend — without
   which that backend SIGABRTs (`exit code 134`) right after the frontend loads.
2. **From the Windows host** (has `dotnet`), publish the server for `linux-x64` — that's
   the RID the container needs, since Rider itself runs inside it regardless of the
   host OS — and the TestLogger (no RID needed; see "Bundling the TestLogger" above):
   ```
   dotnet restore src/LSP/Reqnroll.IdeSupport.LSP.Connector/Connector/Connector.csproj --runtime linux-x64
   dotnet publish src/LSP/Reqnroll.IdeSupport.LSP.Server/Reqnroll.IdeSupport.LSP.Server.csproj --configuration Release --runtime linux-x64 --self-contained true --output src/Rider/downloaded-server/linux-x64
   dotnet publish src/Core/Reqnroll.IdeSupport.TestLogger/Reqnroll.IdeSupport.TestLogger.csproj --configuration Release --output src/Rider/downloaded-testlogger
   ```
3. **Inside the container**, the published server binary needs its executable bit set —
   Windows bind mounts don't reliably preserve it (the TestLogger is a managed `.dll`,
   never executable directly, so it needs no such step):
   ```
   chmod +x src/Rider/downloaded-server/linux-x64/Reqnroll.IdeSupport.LSP.Server
   ```
4. **Inside the container**, bootstrap the Gradle wrapper once (see "First-time setup"
   above), then launch the sandbox:
   ```
   cd src/Rider
   ./gradlew runIde
   ```
   `devcontainer.json` sets `ORG_GRADLE_PROJECT_lspServerBuildDir`/
   `ORG_GRADLE_PROJECT_lspTestLoggerBuildDir` in `containerEnv`, so Gradle automatically
   uses the CI-style external build dirs above and never needs `dotnet` for its own
   bundling — no `-P` flag required here.
5. First run downloads the Rider platform SDK (large, one-time). A sandboxed Rider
   window should eventually appear on the Windows desktop via WSLg.

### Testing against a real host solution (optional)

For manual testing against an actual .NET solution outside this repo (e.g. Reqnroll's
Quickstart sample) rather than a scratch project under `/workspaces/rider-samples`, bind
mount it in. The host path is inherently machine-specific, so it isn't a fixed entry in
the committed `devcontainer.json` — add your own `mounts` line locally instead:

1. Set an environment variable on the **host** (Windows) pointing at the solution's
   folder, e.g. in PowerShell:
   ```
   [Environment]::SetEnvironmentVariable("REQNROLL_HOST_SOLUTION_DIR", "C:\Users\you\source\repos\Quickstart", "User")
   ```
   (restart your terminal/VS Code afterward so the new variable is visible)
2. Add a line to your local (uncommitted) copy of `src/Rider/.devcontainer/devcontainer.json`'s
   `mounts` array:
   ```
   "source=${localEnv:REQNROLL_HOST_SOLUTION_DIR},target=/workspaces/host-solution,type=bind"
   ```
3. Rebuild the container. The solution is then reachable at `/workspaces/host-solution`
   in Rider's Open dialog. Also needs a real .NET SDK inside the container to restore —
   see the "Devcontainer" manual-verification section above; the devcontainer installs
   one via `dotnet-install.sh` for exactly this reason (among others).

Don't commit the `mounts` line — `${localEnv:...}` resolves to an empty/invalid path (and
fails the container build) for anyone who hasn't set the variable, so this only belongs
in your own working copy.

### What to check

Applies regardless of which track launched the sandbox.

1. Open/create a small scratch project containing a `.feature` file to trigger
   `ReqnrollLspServerSupportProvider.fileOpened`. In the devcontainer, create it under
   `/workspaces/rider-samples` (a dedicated named volume, mounted in
   `devcontainer.json`) rather than anywhere under the repo checkout — it persists
   across container rebuilds the same way the repo does, but stays outside the git
   working tree entirely. Confirm the server actually started:
   - the LSP status widget / "Language Servers" view in Rider should list "Reqnroll";
   - `ps aux | grep Reqnroll.IdeSupport.LSP.Server` (or Task Manager, on the native
     track) should show the process running;
   - the sandbox's `idea.log` (under `build/idea-sandbox/.../log/`) should show the LSP
     initialize handshake, with no errors from `ReqnrollServerPathResolver`.
2. Beyond "does the server start," worth checking the actual feature surface once it's up:
   - `.feature` files: Gherkin keywords/tags/step text are colored (custom `reqnroll.*`
     semantic tokens — Rider's default color scheme doesn't style all of them distinctly
     out of the box; see `ReqnrollSemanticTokensSupport`'s fallback-key choices if a
     specific token type looks unstyled), undefined/ambiguous steps are highlighted, "Define
     missing step(s)" code actions appear on undefined steps, Go to Step Definition (F12)
     jumps into the bound `.cs` method, and the bound method name appears as an inlay hint
     at the end of each step line.
   - `.cs` files: each step-definition method shows a "N step usages" CodeVision lens above
     it; clicking navigates to (or lists) the matching feature-file steps. Right-click → Find
     Step Usages does the same from the caret.
   - Tools menu → Reqnroll → Find Unused Step Definitions scans the whole workspace.
   - None of the above needs an explicit rebuild between edits: `publishServer`'s Gradle
     inputs cover the full `src/LSP`/`src/Core` source trees (content-hashed), so
     `./gradlew runIde` republishes automatically whenever server-side source actually
     changed and skips it (fast) when it didn't — a stale binary shouldn't be the culprit
     if something doesn't reflect a recent server-side change. `publishTestLogger`'s
     inputs are scoped to just `src/Core/Reqnroll.IdeSupport.TestLogger`, same idea.
     (Devcontainer track only: neither applies to the `-PlspServerBuildDir`/
     `-PlspTestLoggerBuildDir` external-build-dir flow, which skips both tasks entirely —
     republish manually via step 2 above after server/logger changes.)

## Logging

VS and VS Code can both tee every LSP JSON-RPC message (both directions), when their opt-in switch is on
(`REQNROLLVS_TRACE_SERVER` in VS, `reqnroll.trace.server` in VS Code), into an
`[LSP - HH:mm:ss] {"isLSPMessage":true,...}` file consumable by
[lsp-viewer](https://lampepfl.github.io/lsp-viewer/) — `LspInspectorLogger` on each
side. **That isn't replicable on Rider**: `com.intellij.platform.lsp.api`'s
`LspServerDescriptor`/`ProjectWideLspServerDescriptor` only exposes `createCommandLine()`
and `startServerProcess()` — the platform spawns the subprocess and owns its stdio pipes
directly, with no interceptor/middleware hook like VS's `IDuplexPipe`-based
`ILspMessageInterceptor` chain (`LspServerConnectionService.cs`) or vscode-languageclient's
`traceOutputChannel`. `LspServerListener` only exposes `serverInitialized`/`serverStopped`
lifecycle callbacks, not raw traffic. For wire-level tracing on Rider, use the platform's
own built-in mechanism instead: `Help → Diagnostic Tools → Debug Log Settings`, add
`#com.intellij.platform.lsp`, then check `idea.log` — it's the platform's own internal
format, not our lsp-viewer JSON, but it's the only supported path.

What *is* replicable: the general client-side glue log (plugin lifecycle/diagnostics —
resolved server path, launch command, exceptions — not wire traffic). `ReqnrollDebugLogger`
(`src/main/kotlin/com/reqnroll/ide/rider/logging`) mirrors the VS extension's
`AsynchronousFileLogger`/`SynchronousFileLogger` convention
(`src/Core/Reqnroll.IdeSupport.Common/Logging`): appends to
`<Reqnroll log dir>/reqnroll-rider-ext-<yyyyMMdd>-<pid>.log`, pruned after 10 days. Log
directory follows the VS Code extension's per-OS convention (`logPaths.ts`
`resolveLogDirectory`) rather than the Windows-only VS one, since this plugin runs on the
JVM across the same OSes VS Code does:
- Windows: `%LOCALAPPDATA%\Reqnroll\logs`
- macOS: `~/Library/Logs/Reqnroll/logs`
- Linux: `~/.local/share/Reqnroll/logs`

This is a separate log from the *server's* own `reqnroll-<ide>-*.log` (governed by
`--log-level`, which `runIde` sets to `Verbose` automatically — see "Bundling the LSP
server" above) — `ReqnrollDebugLogger` only covers the plugin's own client-side glue.

**A third log, `reqnroll-lsp-connector-<yyyyMMdd>-<pid>.log`, comes from the out-of-process
Connector** (the child process the server spawns per binding-discovery run) — and because
`runIde`'s sandbox forces `--log-level Verbose`, **every discovery run in a dev sandbox writes one
of these**, unlike a real installed plugin (`Warning` by default), which writes one only when a
discovery run actually fails. This isn't a Rider-specific mechanism — it's the same
buffer-until-`--log-level Info`-or-error behavior described in
[../LSP/CONTRIBUTING.md](../LSP/CONTRIBUTING.md#connector-logging-buffered-and-gated-by---log-level-not-a-separate-switch);
listed here because `resolveLogLevel(isDevSandbox)`'s `Verbose` default (see "Known follow-ups"
below) means Rider contributors see it far more often than VS/VS Code contributors at their own
defaults. Don't confuse it with `ReqnrollDebugLogger`'s own `reqnroll-rider-ext-*.log` above — the
`-lsp-connector-` file has nothing plugin-specific in it at all, and its filename doesn't carry an
`ide` segment naming Rider, since the Connector doesn't know which IDE launched its parent server.

## Testing

Pure-logic tests (no IntelliJ Platform fixture needed) are written — `kotlin("test-junit5")`
is wired into `build.gradle.kts`, `./gradlew test` runs them:

- `ReqnrollServerPathResolverTest` — RID/binary-name selection for each `(os.name, os.arch)`
  combination. The resolver's RID logic is `internal` and explicitly parameterized
  (`rid(osName, osArch)`, `isWindows(osName)`, `binaryName(osName)`) specifically so this
  doesn't need to mutate real `System` properties.
- `ProjectFileRoleTest` — `.feature`/`.cs` classification, case-insensitivity, untracked
  extensions falling back to `null`.
- `DocumentActivationStateTest` — every phase transition from the ported
  `DocumentActivationState.cs`, including the issue #85 activation-before-open ordering and
  the close/reopen reset.
- `ReqnrollSemanticTokensSupportTest` — every one of the 11 `reqnroll.*` legend types actually
  has a `TextAttributesKey` mapping (guards against silently losing color for a type if the
  legend grows and the mapping isn't updated to match).
- `ReqnrollLspServerDescriptorTest` — `resolveLogLevel(isDevSandbox)` picks Verbose/Warning
  correctly. Pulled out to `internal` on the companion object for the same reason as
  `ReqnrollServerPathResolver`'s RID logic: parameterized instead of reading the real
  `reqnroll.devSandbox` system property directly.
- `FindUnusedStepDefinitionsActionTest` / `FindStepUsagesRunnerTest` — the popup-row label
  formatting (`renderLabel`) for both custom-command result lists, including the
  null-optional-field omission behavior. Pulled out to `internal` for the same reason.

`intellijPlatform { testFramework(TestFrameworkType.Platform) }` is wired in (issue #566),
unlocking IntelliJ Platform fixture-based tests — but **only application-level ones**:
- `ReqnrollFeatureFileTypeRegistrationTest` — confirms `.feature` resolves to
  `ReqnrollFeatureFileType`/`ReqnrollFeatureLanguage` through plugin.xml's `fileType` extension
  at runtime (catches wiring typos `verifyPlugin`'s bytecode-level checks don't, since they never
  actually load the extension point), via `FileTypeManager.getInstance()` — an *application*-level
  service — under a plain `ApplicationRule` (`org.junit.ClassRule`; JUnit3/4-style tests run via
  the `org.junit.vintage:junit-vintage-engine` also added for this, alongside the pre-existing
  `kotlin("test-junit5")` engine).

**Found empirically, corrects this section's previous assumption:** `BasePlatformTestCase`
(the IntelliJ Platform's standard *project*-level fixture) does not work against this plugin's
`intellijPlatform { rider(...) }` target at all — confirmed live, issue #566: every
`BasePlatformTestCase` test failed identically, regardless of what it exercised, with
`PluginException: solution can't be null` thrown from
`RiderProtocolProjectSessionsManager.registerLocalSession` while the fixture's `Project` is being
initialized. That's Rider's own `ClientProjectSessionsManager` project service (registered
unconditionally for every `Project` under a Rider-type sandbox, nothing to do with this plugin's
code) requiring a real backend `solution`, which a lightweight test-fixture project never has.
This matches JetBrains' own guidance that Rider plugins need their TestNG-based
`com.jetbrains.intellij.resharper:resharper-test-framework` (`BaseTestWithSolution` and similar —
a real backend spun up against real `.sln`-shaped test data) for anything that needs a live
`Project`, not the generic `BasePlatformTestCase`/JUnit setup `testFramework(TestFrameworkType.Platform)`
alone provides. That's a materially bigger, separate lift (different test runner alongside the
JUnit5 one already in use here, real backend startup, test-data solutions) — out of scope for
issue #566; still TODO:
- `ReqnrollLspServerSupportProvider.fileOpened` — needs a real `Project` to construct/pass to a
  fake/spy `LspServerStarter`.
- `ReqnrollLspServerDescriptor.isSupportedFile`/`createCommandLine()` — `isSupportedFile` needs a
  real `Project`-scoped `VirtualFile` (the `--log-level` value itself is covered by
  `ReqnrollLspServerDescriptorTest` above); `createCommandLine()` also needs a real bundled server
  binary on disk.
- `ReqnrollRunnableProjectsListener`/`ReqnrollProjectFilesSync`/`ReqnrollDocumentActivationSync`/
  `ReqnrollProjectBaseline.buildProjectLoadedParams` — each needs a real
  `Project`/`RunnableProjectsModel`/`FileEditorManager` fixture to test the event-wiring itself
  (the pure logic each delegates to — `ProjectFileRole.classify`, `DocumentActivationState` — is
  already covered above).
- `StepUsagesCodeVisionProvider`/`ReqnrollFeatureInlayHintsController` — need a real
  `Editor`/`PsiFile` fixture (itself `Project`-scoped); the request/response plumbing they call
  (`ReqnrollRequestSender`) is thin glue over the suspend `LspServer.sendRequest`; its result mapping
  (`LspRequestResult`, the rename/comment/format outcomes) is unit-tested, the wait itself is not.
- Deferred: a full end-to-end functional test (real Rider sandbox, open a `.feature`
  file, confirm the LSP connection comes up and `reqnroll/*` notifications actually arrive)
  — expensive; revisit once there's been at least one live `runIde` verification pass to
  know what "working" looks like concretely.

## Known follow-ups

- ~~Debug builds always bundle/launch the Release LSP server at Warning log level~~ **Fixed.**
  `publishServer` now publishes with `--configuration Debug` when invoked via `runIde` (detected
  from `gradle.startParameter.taskNames`) and `Release` otherwise (`buildPlugin`/CI unaffected).
  `runIde`'s JVM also gets a `reqnroll.devSandbox=true` system property, which
  `ReqnrollLspServerDescriptor.createCommandLine()` reads to pick `--log-level Verbose` instead of
  `Warning` in the dev sandbox.
- ~~`GenericOutProcReqnrollConnector`/`OutProcReqnrollConnector.RunDiscovery` logs "Unable to find
  connector: dotnet" on every build~~ **Fixed.** Root cause: on non-Windows
  (`ResolveNonWindowsDotNetCommand`), when `DOTNET_ROOT` is unset, `GetDotNetCommand()` returns the
  literal string `"dotnet"` (relying on `PATH` resolution at process-launch time), but
  `RunDiscovery`'s existence check (`File.Exists(connectorPath)`) could never succeed for a bare
  command name — `File.Exists` doesn't do `PATH` search — so it always short-circuited with this
  misleading error, even when `dotnet` genuinely was resolvable and would launch fine. (Confirmed
  this wasn't just a dev-container environment gap: Rider's own Test Explorer can build and run the
  generated NUnit tests in the same sandbox, so `dotnet` facilities are genuinely available there.)
  The same flawed check was duplicated one layer down in `ProcessHelper.RunProcessInternal`. Both
  now only apply `File.Exists` when the path looks like an actual file path (has a directory
  component); a bare PATH-relative command is trusted to resolve at launch time, and a genuine
  failure to resolve it now surfaces as a real process-launch error instead of a bogus pre-check.
