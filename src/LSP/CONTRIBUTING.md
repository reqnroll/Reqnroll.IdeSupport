# Contributing to the Reqnroll LSP Server

## Prerequisites

- [.NET SDK](https://dotnet.microsoft.com/download) 10.0 or later (matches the `net10.0`
  `TargetFramework` used across the solution's `.csproj` files)
- A `.feature`-file-aware editor is optional for server-only work — the integration specs exercise
  the server directly without any IDE attached (see below)

## Repository layout

```
src/LSP/
  Reqnroll.IdeSupport.LSP.Core     ← Reqnroll LSP functionality with no hosting/OmniSharp/MediatR plumbing
                                      (netstandard2.0, IDE-agnostic): Gherkin parser, binding registry, matching,
                                      per-capability logic, project-scope model (Workspace/), IDE behaviours (Ide/)
  Reqnroll.IdeSupport.LSP.Server   ← the LSP server (net10.0 console exe, OmniSharp.Extensions.LanguageServer host)
    Hosting/                       ← Program.cs, DI wiring (ConfigureServer), LanguageServerOptions extensions,
                                      ClientIdeContext, ProjectPreloadListener
    Features/<capability>/         ← OmniSharp/custom-request handlers with their Params/Response/Options types beside them
                                      (registered via OnRequest/OnNotification or OmniSharp base classes — see
                                      "Handler naming and registration" below)
    Pipeline/                      ← MediatR notification handlers for internal pipeline events
                                      (e.g. BindingRegistryChangedNotification, MatchCacheChangedNotification)
    Protocol/                      ← cross-cutting protocol pieces only (ReqnrollMethodProvider, Documents/ helpers)
    Workspace/                     ← ILspWorkspaceScopeManager — the two-tier folder/project model (scope + membership
                                      handling; the project model itself is LSP.Core/Workspace)
    Discovery/                     ← BindingRegistryProviderRouter, ConnectorBindingRegistryProvider
                                      (out-of-proc reflection discovery) and CSharpBindingDiscoveryService
                                      (in-proc Roslyn source-level discovery)
    Telemetry/, Performance/       ← telemetry sinks and session events, FeatureUsage/ counters; Performance/ = perf sampling

  Where a new type goes (Core vs Server): see "Where code goes" in
  docs/LSP-IDE-Support-Architecture.md ("Where code goes") — Core takes whatever implements Reqnroll LSP
  functionality regardless of plumbing; Server takes the plumbing and the timing/scheduling semantics.
  Reqnroll.IdeSupport.LSP.Connector ← out-of-process reflection-based binding discovery: one .NET build
                                      (Reqnroll-Generic-net6.0, rolls forward to the newest installed runtime)
                                      and one .NET Framework build (Reqnroll-Generic-net462, AnyCPU) plus its 32-bit
                                      twin (Reqnroll-Generic-net462-x86, for test assemblies built for x86); invoked as
                                      a short-lived child process by the server, never referenced in-proc

src/Core/Reqnroll.IdeSupport.Common ← shared config/logging/analytics contracts, referenced by everything
```

Start with [docs/LSP-IDE-Support-Architecture.md](../../docs/LSP-IDE-Support-Architecture.md) — it's
the canonical map of the server's internals (workspace model, membership index, discovery pipeline,
event flow). [docs/features/README.md](../../docs/features/README.md)
has the per-feature (F1–F20) design and as-built notes for whatever handler you're touching.

## Building

```sh
dotnet build src/LSP/Reqnroll.IdeSupport.LSP.Server/Reqnroll.IdeSupport.LSP.Server.csproj
```

The server is a self-contained, cross-platform executable. Each IDE client bundles its own
publish of it (see the client-specific CONTRIBUTING guides), so you don't normally need to
`dotnet publish` for local server-only work — `dotnet build`/`dotnet test` is enough.

## Testing

Three layers, in increasing order of end-to-end fidelity:

```sh
# Unit tests (xUnit + NSubstitute + AwesomeAssertions — note: Should() is AwesomeAssertions, not FluentAssertions)
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Reqnroll.IdeSupport.LSP.Server.Tests.csproj
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests/Reqnroll.IdeSupport.LSP.Core.Tests.csproj

# Integration specs — Reqnroll .feature BDD scenarios, run against a REAL server hosted in-process
# over an in-memory pipe (LspServerHarness / LspScenarioContext), simulating an IDE client.
dotnet test tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs/Reqnroll.IdeSupport.LSP.Server.Specs.csproj
```

Some spec scenarios are `@ignore`-tagged for genuinely unimplemented features — seeing
`Skipped: N` in the spec run output is expected, not a failure.

For end-to-end IDE verification (does a change actually behave correctly when a real IDE talks to
the server), you need one of the IDE clients — see
[../VisualStudio/CONTRIBUTING.md](../VisualStudio/CONTRIBUTING.md) or
[../VSCode/CONTRIBUTING.md](../VSCode/CONTRIBUTING.md).

## Performance benchmarking

The server ships with a dedicated benchmarking tool implementing
[Performance Verification Layer 2](../../docs/architecture/performance.md)
(reproducible end-to-end protocol benchmarks against a pinned corpus) — separate from
`dotnet test` because it's a measurement *tool* run on demand, not an assertion suite you want in
the normal test sweep.

```
tests/Performance/
  Reqnroll.IdeSupport.LSP.Server.Benchmarks       ← console tool (CLI, entry point)
  Reqnroll.IdeSupport.LSP.Server.Benchmarks.Core  ← harness, scenarios, latency recorder, reporters
  Corpus/                                          ← the pinned, committed benchmark workload
```

The corpus (`tests/Performance/Corpus/`) is **pinned by what's committed**, not by a byte hash —
`corpus.manifest.json` records a structural fingerprint (feature/scenario/step counts, binding
pattern count, and the bound/unbound/ambiguous match-mix), and `CorpusDriftTests` (in the regular
`Reqnroll.IdeSupport.LSP.Server.Tests` suite) asserts the committed corpus still matches it. If
that test fails, something changed the corpus's *shape* — find out why before assuming it's safe
to re-pin.

### Running it

```sh
# Isolated per-operation numbers — the "contract check" against the §9 targets.
dotnet run --project tests/Performance/Reqnroll.IdeSupport.LSP.Server.Benchmarks -- run

# Full CLI reference (commands, options, corpus regeneration) — always up to date, read this first:
dotnet run --project tests/Performance/Reqnroll.IdeSupport.LSP.Server.Benchmarks -- --help
```

By default the server is hosted **in-process** over an in-memory pipe (fast, reproducible, no
process boundary). Pass `--out-of-process` to instead spawn the built server exe and talk to it
over stdio — the real production transport, including actual process-launch cost; use this when
you specifically want to gauge process/stdio overhead or measure realistic cold-start latency.

Useful options on `run`:

| Option | Purpose |
|---|---|
| `--iterations <n>` / `--warmup <n>` | Measured / discarded iterations per interactive operation (defaults: 50 / 10) |
| `--files <n>` | How many corpus feature files to cycle through (default 50, the whole corpus) — avoids measuring one over-warmed document |
| `--out <path>` | Write results as JSON (same shape as the future CI regression-tracking baseline) |
| `--corpus-assembly <path>` | Path to a **built** corpus bindings assembly; enables the scenarios that need a loaded corpus project: binding discovery, rename, find-unused, `reqnroll.json` reconfiguration and project membership (skipped, never faked, without it) |
| `--assert` | Enforce the absolute §9 targets and exit non-zero on a miss — **only on a designated reference machine**, shared/CI hardware is too noisy for absolute pass/fail (or set `REQNROLL_PERF_REFERENCE_MACHINE=1`) |
| `--no-batch` | Skip the batch scenarios (cold-start scan) for a quick run |

There's also a `session` command that models one user actively editing a document — bursts of
requests (semantic tokens, outline, folding, completion) racing the diagnostics push, with a
configurable fraction cancelled mid-flight to exercise `$/cancelRequest`. It measures latency
*under load*, so its numbers will be ≥ the isolated `run` numbers by design; it's report-only
(no `--assert`), meant to catch load-dependent regressions the isolated numbers can't see.

The suite also covers the LSP-server test-outcome pipeline (#700/#702, benchmarked by #714): the
outcome store, the loopback NDJSON ingest path, the throttled `reqnroll/testOutcomes/changed` push
and persistence. The scenarios drive the listener directly over a loopback socket the way the bundled
VSTest logger does, instead of shelling out to `vstest` — that is what keeps them hermetic and
reproducible. Two things to know before extending them:

- **The outcome store is redirected for the whole run.** Both `run` and `session` point the server at
  a per-run temp file via `REQNROLL_TEST_OUTCOMES_PATH` before the first server starts
  (`TestOutcomePersistence.FilePathEnvironmentVariable` — the same seam `REQNROLL_MTP_SESSIONS_DIR`
  and `REQNROLL_TESTLOGGER_FILE` give their own state files). Without it, any
  `getOutcome`/`registerRun` scenario would measure *and overwrite* your real 30-day
  `%LOCALAPPDATA%\Reqnroll\test-outcomes.json`. The variable is unset in every normal session, and the
  redirect covers `--out-of-process` too, since the spawned exe inherits the benchmark's environment.
- **The persistence-scale scenario deliberately writes ~10k methods**, across containers that are
  missing, rebuilt-since and fresh, because that mix is what a real 30-day history looks like. Its
  `testOutcomes/persistence#load` and `#save` numbers are therefore dominated by JSON parsing and
  container stats — do not read them as the lookup's own cost; that is `getOutcome#found`.

**Regenerating the corpus** (only when you deliberately want to change its size/shape — e.g. you
changed the generator's feature/pattern counts):

```sh
dotnet run --project tests/Performance/Reqnroll.IdeSupport.LSP.Server.Benchmarks -- generate-corpus
```

This rewrites `Features/`, `Bindings/`, `reqnroll.json`, and `corpus.manifest.json` under
`tests/Performance/Corpus/` — review the diff and commit it; committing the regenerated files *is*
what re-pins the corpus. Don't regenerate just to make a failing `CorpusDriftTests` pass without
understanding why it failed first.

## Handler naming and registration

- **Name handlers after the LSP message they implement, not their role in the internal pipeline**
  (e.g. `TextDocumentSyncHandler`, not `DocumentChangeCoordinator`) — keeps handler names
  discoverable against the LSP spec.
- **Prefer OmniSharp's own base interfaces/classes + `options.AddHandler<T>()`** for standard LSP
  methods; that gets you dynamic capability registration for free. Fall back to manual
  `options.OnRequest`/`OnNotification` registration (see `LanguageServerOptionsExtensions.cs`) only
  for custom `reqnroll/*` methods, or where a specific client (usually VS) has a proven issue with
  dynamic registration for that capability — don't reach for the manual path by default.
- Custom `reqnroll/*` protocol surface (params DTOs, method-name constants) lives under
  `Protocol/` — add new custom methods there rather than inline string literals.

## Value types: class, record or record struct

Choosing between a class, a `record` and a `readonly record struct` follows
[design-decisions.md §9](../../docs/architecture/design-decisions.md): records only where two instances
with equal members are the same thing. Bindings, matches, registries and tree nodes have identity and
stay classes; path-aware or snapshot-aware equality is written by hand in a sealed class.

## Server logging and trace verbosity

The server accepts three independent command-line flags, each defaulting to a quiet level so a
normal session doesn't write maximum-verbosity output indefinitely. All are parsed in
`Hosting/Program.cs` (`ParseLogLevel`/`ParseProtocolLogLevel`/`ParseTraceLevel`):

| Flag | Values | Default | Controls |
|---|---|---|---|
| `--log-level` | `Off`/`Error`/`Warning`/`Info`/`Verbose` | `Warning` | The server's own app-level `IDeveroomLogger` file (`reqnroll-*-server-*.log`) — parses, discovery, handler activity. Also decides whether the out-of-process **Connector** persists its own log file for a routine run — see [Connector logging](#connector-logging-buffered-and-gated-by---log-level-not-a-separate-switch) below; there is no separate flag for that. |
| `--protocol-log-level` | `Off`/`Error`/`Warning`/`Info`/`Verbose` | `Warning` | OmniSharp's own internal diagnostics (request dispatch, DryIoc, JSON-RPC plumbing), fed to both `window/logMessage` and a dedicated `reqnroll-*-protocol-*.log` file. Deliberately independent of `--log-level` — turning up app logging shouldn't also flood the client's Output panel with library internals, and vice versa. |
| `--trace` | `Off`/`Messages`/`Verbose` | `Off` | F41: seeds the LSP protocol trace level (`$/logTrace`) before the client connects. |

`--trace`'s value is only a starting point — the effective trace level is resolved with the
following precedence (see `ConfigureServer`'s `initialTrace` parameter and
`ResolveInitialTrace`):

1. The `--trace` command-line default.
2. `InitializeParams.Trace`, applied once in `OnInitialized` — but only when the client actually
   sent something other than `Off`, since `Off` there is indistinguishable from "the client didn't
   set this field at all" and must not silently clobber an explicit `--trace` default.
3. `$/setTrace` (`SetTraceNotificationHandler`), which can set any value — including back to
   `Off` — at any time after that.

Each IDE's glue component sets its own defaults for these three flags when spawning the server;
see [../VisualStudio/CONTRIBUTING.md](../VisualStudio/CONTRIBUTING.md) and
[../VSCode/CONTRIBUTING.md](../VSCode/CONTRIBUTING.md) for what each one passes.

## Server IDE identity (`--ide`) and its `ClientInfo` fallback

`--ide <identifier>` (`visualstudio` / `vscode` / `rider`) is the fourth startup argument, and the
only one that isn't about verbosity. It is parsed in `Program.Main` and handed to
`ClientIdeContext`, the singleton that resolves the client identity and exposes it as
`ClientIdeContext.Behaviours` (an `IdeBehaviours` record). Handlers branch on a behaviour, never on an IDE name:
`IdeBehavioursResolver` is the one place that maps identity (and version) to behaviours. See
"IDE behaviours" below before adding another per-IDE branch.

It has **two** sources, resolved in this order (issue #709):

1. **`--ide`** — the primary source, and the only one available before the client connects. That
   matters: the log-file prefix (`LspIdeSupportLogger` reads it in its constructor) and the
   `initialize`-time capability decisions in `Program.ConfigureServer` both depend on it, so a
   client that fails to pass it would otherwise stay unidentified for the whole session.
2. **`InitializeParams.ClientInfo`** — the LSP-standard `{name, version}` the client self-reports
   in the `initialize` request. It arrives *after* the DI container was built, so
   `ClientIdeContext.ApplyClientInfo` (called from `OnInitialized`) fills the identity in only when
   `--ide` was absent. `ClientInfo.Name` is a free-form product name ("Visual Studio Code"), not an
   identifier, so it is mapped by an ordered, case-insensitive **substring** table in
   `MapClientInfoNameToIde` — order is load-bearing there ("visual studio code" must be tested
   before "visual studio", or every VS Code client would be handed Visual Studio's push-based
   semantic-token path). An unrecognized name resolves to nothing rather than being guessed at.

`--ide` always wins, so this changes behaviour only for a client that omits the flag; every shipped
client still passes it, and no client's capability negotiation moves.

Because the identity is only fully known at `initialize`, the server logs it there, at Info:

```
2026-09-28T11:02:14.517Z [Info   ] Program+<>c.ApplyClientIdentity (tid=1): Client identity: --ide=visualstudio, clientInfo=Visual Studio (17.14.0), effective ide=visualstudio
```

`--ide=<none>` with a resolved `effective ide=…  (resolved from ClientInfo)` is the fallback firing;
`clientInfo=<none>` means the client sent no `ClientInfo` at all. The line is suppressed at the
default `--log-level Warning` — raise it to `Info` to see it.

One known limitation: `LspIdeSupportLogger` derives its file prefix from the identity present when
it is constructed, which is before the client connects. A client that omits `--ide` and is
identified only via `ClientInfo` therefore still gets the neutral `reqnroll-lsp-server-*.log`
prefix, while everything else (capabilities, handlers, telemetry `IdeClient`) uses the resolved
identity.

## IDE behaviours

Behaviour that differs between IDE clients is expressed as **behaviours**: named flags on the
`IdeBehaviours` record (`LSP.Core/Ide/IdeBehaviours.cs`), exposed as `ClientIdeContext.Behaviours`. A behaviour
records a quirk or limitation we found through our own development and debugging — it is
deliberately *not* an LSP-spec client capability, and it is named for the behaviour
(`RequiresPushedSemanticTokens`, `AppliesRenameResponseEditNatively`), not the IDE.

- **One place decides.** `IdeBehavioursResolver.Resolve(ide, clientVersion)` maps identity (and
  version) to behaviours. If a client's behaviour changes in a new IDE version, edit the rule there
  and nowhere else; the handlers do not change. The evidence note for the opt-in
  `SupportsCodeLensResolve` behaviour lives there too.
- **Handlers branch on behaviours, never on an IDE name.** To add a workaround: add a documented
  behaviour, set it for the affected client(s) in the resolver, add a resolver test, and read
  `_clientIde.Behaviours.<Behaviour>` in the handler. An unrecognized client gets `IdeBehaviours.None`
  (the standard-LSP baseline), so a new client opts in to workarounds explicitly.
- **Behaviours are recomputed at `initialize`.** `ApplyClientInfo` re-resolves them once `ClientInfo`
  has supplied the identity (when `--ide` was absent) and the version. Don't capture
  `Behaviours` in a constructor; read it per request.
- **Identity is still used for labelling** (log file prefix, telemetry `IdeClient`), via
  `ClientIdeContext.Ide`; just don't make behavioural decisions from it.
- **Testing.** Handler tests can force behaviours with the internal
  `new ClientIdeContext(ide, new IdeBehaviours { ... })` seam instead of faking an IDE name.

## Debugging

Runtime logs land in `%LocalAppData%\Reqnroll\logs\` (Windows) / `~/.local/share/Reqnroll/logs/`
(macOS/Linux), pruned after 10 days (`ReqnrollLogPaths`/`ConnectorLogPaths`). Every .NET-side log
file (server, Connector, VS/VS Code file sinks) shares one canonical preamble — UTC timestamp,
level, origin, thread id (`LogLineFormatter.FormatPreamble`) — so entries from different
files/processes can be correlated by timestamp alone:

```
2026-09-07T14:13:02.891Z [Info   ] ConnectorDiscoveryService.RunDiscovery (tid=17): [DemoProjectWithExternalAssembly] Discovery complete in 566ms (connector pid=36644): 7 step definition(s), 0 hook(s).
```

Rider's `reqnroll-rider-ext-*.log` is the one exception: `ReqnrollDebugLogger.kt` deliberately omits
the origin/tid segment (Kotlin has no `[CallerFilePath]` equivalent, and tid isn't meaningful for a
mostly-single-threaded plugin glue log — see that file's own doc comment) — timestamp and level
still match, just without the trailing `origin (tid=n):` part:

```
2026-09-07T14:45:48.580Z [Warning] ReqnrollRequestSender: no Reqnroll LSP server running
```

File names follow `reqnroll-{ide}-{role}[-debug]-{yyyyMMdd}-{pid}.log` — the PID (of the process
that wrote it, resolved once at construction) makes concurrent instances (two VS windows, an LSP
server plus its Connector children) never collide on one file, and lets you match a specific run
back to a specific process. The `-debug` segment only appears in DEBUG builds (`SynchronousFileLogger.GetLogFile`).

The PID only separates *processes*. Within one process, create exactly one `SynchronousFileLogger`
per `{ide, role}` and share it: each instance serializes writes only with its own lock, so two
instances on the same file hit a sharing violation under concurrent writes, and the swallowed
error silently drops the line (issue #748). The VS extension shares `ExtensionHostLogger.Instance`
in `devenv.exe` and `CodeLensHostLogger.Instance` in the CodeLens ServiceHub host for this reason
(see [../VisualStudio/CONTRIBUTING.md](../VisualStudio/CONTRIBUTING.md)).

- `reqnroll-<ide>-server-[debug-]<date>-<pid>.log` — the server's own log output (parses,
  discovery, handler activity, stack traces on server-side failures), at the level set by
  `--log-level` (see below).
- `reqnroll-<ide>-inspector-<datetime>.log` (or the client's own equivalent) — client-side JSON-RPC
  trace of everything that actually crossed the wire; the source of truth for "what did the client
  send/receive."
- `reqnroll-lsp-connector-<date>-<pid>.log` — **the out-of-process Connector's own log**, one file
  per Connector process invocation. The `ide` segment is always the literal `lsp`, not the actual
  client (VS/VS Code/Rider) — the Connector has no way to know which IDE launched its parent
  server. See the next section — unlike every other log here, this one usually doesn't exist at
  all.
- `reqnroll-telemetry-<yyyyMMdd>.jsonl` (UTC date) — **off by default.** Set the
  `REQNROLL_TELEMETRY_DEBUG_LOG` environment variable before launching the IDE to mirror every
  `telemetry/event` the server emits, and every event each host-side transmitter (VS's
  `TelemetryTransmitter`, VS Code's `telemetry.ts`, Rider's `RiderTelemetryTransmitter`) attempts to
  send, to this file as newline-delimited JSON — one line per event: `ts`, `source`, `event`,
  `props`, plus `enabled`/`transmitted`/`error` on the host-side sink. `1`/`true` writes to the
  default path above (`TelemetryDebugLog.DefaultPath`, in this same log directory); any other value
  is treated as an explicit target file path; unset/`0`/`false` disables it. The mirror is
  independent of `REQNROLL_TELEMETRY_ENABLED` (the transmission opt-out) and of whether the event is
  actually transmitted downstream, so it records exactly what was *produced* even when transmission
  is disabled or the event gets dropped — see `TelemetryDebugLog.cs`
  (`src/Core/Reqnroll.IdeSupport.Common/Logging/TelemetryDebugLog.cs`),
  `FileLoggingLspTelemetryService.cs`, `telemetryDebugLog.ts`
  (`src/VSCode/src/logging/telemetryDebugLog.ts`) and `RiderTelemetryDebugLog.kt`
  (`src/Rider/src/main/kotlin/com/reqnroll/ide/rider/telemetry/RiderTelemetryDebugLog.kt`).
- **Sending telemetry from a dev build.** Nothing extra is needed: development builds (VS `DEBUG`,
  VS Code Development host, Rider `runIde`) always send to the dev Application Insights resource
  (`REQNROLL_TELEMETRY_ENV` defaults to `dev`, and a development build ignores `prod`; see the root
  `CONTRIBUTING.md`) unless
  `REQNROLL_TELEMETRY_ENABLED` turns telemetry off. To send to your own resource instead, set
  `REQNROLL_DEBUG_TELEMETRY_CONNECTION_STRING` to its connection string before launching the IDE
  (the Rider dev container forwards it from the host); it replaces the embedded one. See
  `docs/Telemetry-Events-Inventory.md`.

When a bug report only makes sense with more than one of these, ask for them together rather than
guessing from one side.

### Connector logging: buffered, and gated by `--log-level`, not a separate switch

The Connector (`src/LSP/Reqnroll.IdeSupport.LSP.Connector`) is a short-lived child process, one per
binding-discovery run, so unconditionally writing a log file per invocation used to leave a
dozen-plus small files behind after a single IDE session touching a handful of projects — every one
of them empty of anything worth reading, since almost every discovery run succeeds cleanly (issue
#637). `FileLogger` (`Connector/Logging/FileLogger.cs`) fixes this by buffering every line in memory
and only ever touching disk when one of two things happens:

- **A `LogLevel.Error` is logged** — the whole buffer (everything logged so far, not just the error
  line) is flushed, giving you the context leading up to the failure, and every line after that is
  written live. This always happens, regardless of verbosity — a Connector crash or discovery
  failure always leaves an artifact.
- **The Connector was launched with `--file-log`** — every line is written live from the start, same
  as before #637. `OutProcReqnrollConnector.RunDiscovery` adds this flag itself, automatically,
  whenever the LSP server's own `_logger.IsLogging(TraceLevel.Info)` is true — i.e. whenever
  `--log-level` is `Info` or `Verbose`. **There is no separate Connector-logging setting**: turning
  up the server's own verbosity is what turns on Connector file logging too, matching every other
  lever in this family (see [Server logging and trace
  verbosity](#server-logging-and-trace-verbosity) above). The pre-existing `--debug` flag
  (`Debugger.Launch()`) also implies `--file-log`, on the theory that someone attaching a debugger
  almost certainly wants the log too — but `--file-log` is the primary, correctly-wired mechanism;
  don't reuse `--debug` for this.

A run at the default `--log-level Warning` that never hits an error therefore leaves **no
`reqnroll-lsp-connector-*.log` file at all** — no directory is even created. `FileLogger.LogFilePath`
is `null` until the first flush.

When a file *is* written (error, or `--log-level Info`+), correlate it back to the server-side run
that spawned it via the connector PID both sides now share: `ConnectorDiscoveryService`'s
"Discovery complete"/"Discovery failed" lines append `(connector pid=<n>)`, and that same PID is the
one baked into the Connector log's own filename — so `reqnroll-lsp-connector-20260907-36644.log`
is exactly the run behind a server-log line ending `(connector pid=36644)`. This matters because
overlapping discovery runs (several projects loading at once) each get their own Connector process
and their own PID-suffixed file — there's no shared/interleaved Connector log to untangle.

## Multi-IDE considerations

The server serves three IDE clients (VS, VS Code, Rider — all three built, none yet published to their respective marketplaces) from one codebase.
Before adding IDE-specific behavior in server code:

- Gate the workaround on an `IdeBehaviours` flag (`ClientIdeContext.Behaviours`), not on an IDE name —
  don't let one IDE's quirk leak into the generic path. See "IDE behaviours" below.
- If the workaround changes observable protocol behavior, add or adjust the relevant spec scenario
  under a client-specific `.feature` file rather than folding IDE-conditional assertions into a
  generic one.
- Check [docs/LSP-IDE-Support-Open-Questions.md](../../docs/LSP-IDE-Support-Open-Questions.md) —
  several open questions are specifically "does IDE X do Y reliably," and an untested assumption
  there is a common source of subtle bugs.
