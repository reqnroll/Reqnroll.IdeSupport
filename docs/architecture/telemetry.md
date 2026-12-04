# Telemetry Architecture

**Status:** Implemented. Describes the system as it is. Event names and schemas are in [../Telemetry-Events-Inventory.md](../Telemetry-Events-Inventory.md); the code (`TelemetryEvents.cs`) wins if they disagree.
**Audience:** Maintainers adding an event, changing what is transmitted, or touching the transmitters.

## 1. Purpose and scope

This document explains how telemetry gets from the server and the IDE hosts to Application Insights, who is
responsible for what, and the privacy rules every event must obey. It does not list events; see the inventory.

## 2. Overview

```mermaid
flowchart LR
    subgraph Server["LSP server"]
        H["Handlers"]
        ERR["LspErrorTelemetryService<br/>(redacts paths)"]
        USE["IFeatureUsageCounters<br/>+ FeatureUsageFlushService"]
        PERF["IOperationDurationRecorder<br/>PerfSample"]
        ID["IdentityStampingLspTelemetryService<br/>(IdeClient, ServerVersion, SessionId, ClientSessionId)"]
    end
    subgraph Client["IDE host"]
        INT["telemetry/event interceptor"]
        TX["Transmitter<br/>(host-stamped Ide, IdeVersion, ExtensionVersion)"]
        CE["Client-originated events<br/>(install, upgrade, wizards)"]
    end
    AI[("Application Insights<br/>prod or dev resource")]

    H & ERR & USE & PERF --> ID
    ID -->|"telemetry/event"| INT
    INT --> TX
    CE --> TX
    TX --> AI
```

## 3. Flows

```mermaid
sequenceDiagram
    participant H as Handler
    participant R as IOperationDurationRecorder
    participant U as IFeatureUsageCounters
    participant F as FeatureUsageFlushService
    participant S as IdentityStampingLspTelemetryService
    participant C as Client interceptor
    participant T as Transmitter
    participant AI as Application Insights

    H->>R: Measure(operation label)
    R->>U: increment, if the label is in FeatureUsageCatalog
    F->>U: periodically drain
    F->>S: one FeatureUsageSummary event
    H->>S: discrete command event (for user commands)
    S->>C: telemetry/event (stamped)
    C->>T: forward
    T->>AI: send (host stamps Ide, IdeVersion, ExtensionVersion)
```

## 4. Glossary

| Term | Meaning here |
|---|---|
| **Relay** | The server emits `telemetry/event`; the IDE host owns the concrete transmitter. |
| **Transmitter** | The host component that sends to Application Insights: `TelemetryTransmitter` (Visual Studio), `telemetry.ts` / `TelemetryReporter` (VS Code), `RiderTelemetryTransmitter` (Rider). |
| **Client-originated event** | An event that occurs before or independently of the server (install, upgrade, wizard) and is fired by the host. |
| **Feature usage** | In-memory request counts flushed periodically as one `FeatureUsageSummary`, for passive features. |
| **`Perf.Sample`** | A sampled duration event produced by the operation recorder. |
| **Stamping** | Adding `IdeClient`, `ServerVersion`, `SessionId`, `ClientSessionId` (server) and `Ide`, `IdeVersion`, `ExtensionVersion`, `ClientSessionId` (host). |

## 5. Key classes

| Class | Location | Responsibility |
|---|---|---|
| `TelemetryEvents` | `src/Core/…Common/Telemetry` | The single catalogue of event names, shared by server and hosts (VS Code and Rider mirror only client-originated names). |
| `ITelemetryService`, `IErrorTelemetryService`, `ITelemetryTransmitter` | same | Contracts. `IErrorTelemetryService` is the narrow interface (`MonitorError`) `LSP.Core` depends on; `ITelemetryService` extends it with Visual Studio lifecycle members. |
| `TelemetryScrubber`, `ExceptionStackSanitizer` | same | Path and identifier scrubbing. |
| `LspTelemetryService`, `IdentityStampingLspTelemetryService`, `ILspTelemetryService`, `NullLspTelemetryService`, `FileLoggingLspTelemetryService` | `src/LSP/…LSP.Server/Telemetry` | Server-side emission and stamping. |
| `LspErrorTelemetryService` | same | Forwards `MonitorError` as an `Error` event with filesystem paths redacted (`RedactPaths`). |
| `IFeatureUsageCounters`, `FeatureUsageCatalog`, `FeatureUsageFlushService` | `…/Telemetry/FeatureUsage` | Passive usage counting. |
| `IOperationDurationRecorder`, `PerformanceTelemetrySampler` | `…/Performance` | Duration recording and sampled `Perf.Sample`. |
| `TelemetryEventInterceptor` (VS), `registerTelemetry` in `telemetry.ts` (VS Code), `ReqnrollTelemetryEventInterceptor` (Rider) | per client | Forward `telemetry/event` to the transmitter. |

## 6. Behaviour and contracts

- **One Application Insights resource per environment.** All three hosts point at the same resource: the production one
  in a release build, the development one in every other build, chosen at build time through `REQNROLL_TELEMETRY_ENV`.
- **The Visual Studio host uses the standard `Microsoft.ApplicationInsights` SDK.** Rider POSTs directly to the
  ingestion REST endpoint through the JDK's `HttpClient`, since the Java SDK was not justified for one event type.
- **Stamping is split:** the server stamps `IdeClient`, `ServerVersion`, `SessionId` and `ClientSessionId` on everything it emits; each host
  stamps `Ide`, `IdeVersion`, `ExtensionVersion` and `ClientSessionId` on everything it transmits. `ClientSessionId` is the
  client's own per-IDE-process GUID, handed to the server as `--client-session-id` (#1199), so a client-originated
  exception joins to `ServerSessionStarted`.
- **Usage counting is by catalogue.** A handler that records its operation label gets counted if the label is in
  `FeatureUsageCatalog`; no event code is needed. Completion *acceptance* is not observable through standard LSP, so
  counts are of requests.
- **Install and upgrade events originate in the host**, before the server starts. `OpenProject` is server-side, covering
  all IDEs from one place, and `FeatureFileCount` is best-effort (null until the membership baseline arrives).

**Privacy rules.**

- `OpenProject` must not transmit absolute paths, project names or anything identifying the codebase: only aggregate
  counts.
- Error events must scrub messages for file paths and identifying strings before transmission; the server does this
  (`RedactPaths` replaces Windows, UNC and POSIX paths with `<path>`) before the message leaves the process.
- **Consent is not uniform across clients** (decision: [design-decisions.md §7](design-decisions.md)). The Beta is
  opt-out in all three, controlled by `REQNROLL_TELEMETRY_ENABLED`. VS Code also honours VS Code's own
  `telemetry.telemetryLevel` today, because it sends through `TelemetryReporter` from `@vscode/extension-telemetry`
  (`telemetry.ts`); Visual Studio and Rider consult no IDE-level setting yet. The final release gates per client: Rider
  requires persisted consent (opt-in, a marketplace requirement), VS Code also honors `vscode.env.isTelemetryEnabled`
  and `reqnroll.telemetry.enabled`, and Visual Studio uses its own plugin setting and deliberately ignores VS's
  `TelemetrySession.IsOptedIn`. In every client `REQNROLL_TELEMETRY_ENABLED` is a veto only (`0` always disables; it
  never grants consent).
- **Only the clients gate.** The server always emits `telemetry/event` and does not read any consent flag or the kill
  switch; each host drops events when its gate is closed, so revocation is immediate.
- **The `ai.user.id` value is an installation id, not a user id.** It is an anonymous GUID per installation, used to
  approximate the number of installations and follow upgrades. Hosts create it only when the first permitted event is
  sent, never while the gate is closed, and keep it in non-roaming storage: Visual Studio in
  `%LOCALAPPDATA%\Reqnroll\installationid` (`FileInstallationIdStore`, stamped per event by a telemetry initializer),
  Rider in `rider-installationid` in the same Reqnroll application directory (`InstallationIdStore`; not in Rider's config
  directory, which is under the roaming `%APPDATA%` on Windows); VS Code uses `vscode.env.machineId`.
- **Nothing but errors, install and upgrade before a Reqnroll project.** The server decides whether the workspace uses Reqnroll (it is the
  only party that sees every project and owns `ReqnrollProjectDetector`) and says so once with
  `reqnroll/reqnrollProjectDetected`. Each host holds every other event at its single send point until then, and
  computes `Lifecycle.Extension.Loaded` and the daily-use heartbeat only then. `Error.*`, install, upgrade and the
  server start-failure events are never held; the consent gates above still apply to them. The gate is per server
  session: each client closes it again when it starts a new server process (a VS solution swap, a VS Code restart, a
  Rider server start), and Rider keeps one gate per open solution. Details: the inventory's "Reqnroll-project gate".
- **Project-scoped events only for Reqnroll projects.** Inside an open session the server still sends `Project.Opened`
  and the Roslyn `Project.Discovery.Executed` only for projects that use Reqnroll, own a feature file or have a binding
  (`ProjectTelemetryRelevance`; `ide.reqnroll.isReqnrollProject` overrides). `Project.Opened` is sent when a project
  first qualifies, not when it is registered. Details: the inventory's "Per-project gate".
- Every event and its fields is documented in the public inventory.

## 7. Pitfalls and design decisions

1. **Relay through the client; do not transmit from the server.** A server-direct design misses pre-server events and
   duplicates credentials; per-client direct design needs telemetry code in three clients. The relay has the server
   emit once and each host own transport.
2. **A client with no interceptor loses every server event silently.** Rider once had none, so every event reached
   Visual Studio and VS Code but produced zero telemetry for Rider users. Any new client needs an interceptor.
3. **Catalogue passive features; never catalogue discrete commands.** Commands (Go to Definition, Find Usages, Rename,
   …) send their own per-call event. If they were also catalogued each invocation would be counted twice.
4. **Do not widen `ITelemetryService` for server code.** Only `MonitorError` was ever shared between `LSP.Core` and the
   Visual Studio host; everything else is a Visual Studio lifecycle concern. `LSP.Core` types depend on
   `IErrorTelemetryService` directly.
5. **Wire the real service, not a null one.** An access path hardcoded to a no-op (`LspIdeScope.TelemetryService`) once
   silently dropped config-load errors even after the main error path was fixed.
6. **Table formatting on type is not a command event.** It fires per keystroke, so perf sampling covers it instead.
7. **Do not gate in the server.** Consent and the kill switch are applied at each client's receive point
   (`telemetry/event` handler or transmitter), so each client's gate needs a test there. The local debug log
   (`REQNROLL_TELEMETRY_DEBUG_LOG`) is independent of consent and never leaves the machine.
8. **Parse timing is not reported by clients any more.** Visual Studio no longer parses `.feature` files locally; the
   sampled `Perf.Sample` for `didOpen`/`didChange` is the equivalent.

## 8. Known limitations

- "Offered" events (`CodeAction.DefineSteps.Offered`) cannot observe acceptance, because the edit is applied client-side.
- Notification shown/dismissed events from the legacy extension have no equivalent: the current extension has no
  notification system to hook.

## 9. Testing

| Layer | Where |
|---|---|
| Server telemetry services, stamping, redaction, usage counters | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Telemetry` |
| Host transmitters and interceptors | Per-client test projects |
