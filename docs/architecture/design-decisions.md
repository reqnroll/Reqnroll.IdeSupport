# Architectural Decisions and Alternatives Considered

**Status:** Register. Records the main architectural choices and the alternatives that were rejected, so they are not revisited by accident. Product-level decisions and open questions are in the [Open Questions register](../LSP-IDE-Support-Open-Questions.md).
**Audience:** Maintainers and agents about to propose a structural change.

This is a register rather than a design document, so it does not follow the diagram-and-glossary template.

## 1. One LSP server, three thin clients

**Chosen:** a single LSP server shared by Visual Studio, VS Code and Rider.
**Rejected:** three native extensions, each implementing Gherkin parsing, binding discovery and matching separately.

Why:

- The Reqnroll intelligence is identical across IDEs. Writing it three times triples maintenance for a small team.
- LSP is the industry standard for this kind of tooling, so contributors can work on any client without IDE-specific
  expertise.
- The server can be integration-tested alone, by protocol simulation. Native extensions cannot.
- IDE APIs change with each release; the LSP boundary insulates the core logic from that churn.

Accepted cost: some capabilities still need IDE-specific code (CodeLens in Visual Studio, several features in Rider,
comment toggling in all three), and the `--ide` flag with static/dynamic registration would not exist in a fully native
design. See [ide-clients.md](ide-clients.md).

## 2. `OmniSharp.Extensions.LanguageServer` as the framework

**Chosen:** `OmniSharp.Extensions.LanguageServer` 0.19.9.

| Alternative | Why not |
|---|---|
| `Microsoft.VisualStudio.LanguageServer.Protocol` | Low level; no handler framework, all dispatch written by hand. |
| `StreamJsonRpc` alone | JSON-RPC only; no LSP semantics, capability negotiation or handler base classes. |
| Build from scratch | Not justified given OmniSharp's maturity and familiarity. |

Accepted risk: it is a community library, not a Microsoft product. If it becomes unmaintained, the path is to
`Microsoft.VisualStudio.LanguageServer.Protocol` with a thin handler layer. `LSP.Core` is insulated from the framework
layer, so parsing, discovery and matching would not be rewritten. Accepted constraint: it implements LSP up to 3.17;
see [server-protocol.md](server-protocol.md).

## 3. MediatR for downstream events

**Chosen:** MediatR notifications for internal fan-out after the first synchronous state write.
**Rejected:** protocol handlers calling services directly in sequence.

Why: new internal handlers can be added without touching protocol handlers; diagnostics aggregation needs fan-in from
several independent services, which direct calls would couple tightly; tests can inject notification handlers instead of
standing up a server. Accepted cost: indirection that is harder to follow in a debugger, compensated by the flow diagrams
in [server-pipeline.md](server-pipeline.md).

## 4. Roslyn in process, reflection out of process

**Chosen:** Roslyn source discovery runs in the server; only the post-build reflection scan runs in the Connector.
**Rejected:** both out of process.

Why: Roslyn's value is immediacy as the user edits, and out of process it would serialize the full binding payload over
IPC on every edit. Accepted cost: `LSP.Core` carries a Roslyn dependency, which increases startup footprint; Roslyn is
stable and mature. See [binding-discovery.md](binding-discovery.md).

## 5. Client relays telemetry

**Chosen:** the server emits `telemetry/event`, each host transmits.
**Rejected:** direct HTTP from the server (misses pre-server events), or direct HTTP from each client (telemetry code in
three clients). See [telemetry.md](telemetry.md).

## 6. Where code goes: Core versus Server

The rule is about plumbing, not size. `LSP.Core` holds whatever implements Reqnroll functionality without needing
hosting, OmniSharp, MediatR, DI registration or process lifetime. `LSP.Server` holds the plumbing and what is inseparable
from it, including the timing and scheduling semantics of LSP operations. Dependency is one way: Server references Core,
never the reverse, so a type Core needs moves to Core even if it looks like a protocol DTO. See the hub,
[../LSP-IDE-Support-Architecture.md](../LSP-IDE-Support-Architecture.md).

## 7. Telemetry consent: opt-out by default, opt-in only where a marketplace requires it

**Chosen:** the Beta ships the current behaviour (opt-out, controlled by `REQNROLL_TELEMETRY_ENABLED` only). The final
release closes the compliance gaps tracked in #1239, with a per-client gate and opt-in only for Rider.
**Rejected:** opt-in everywhere; reading Visual Studio's own telemetry opt-in.

Why:

- The Beta is a preview meant to gather feedback and matches the previously published plugins.
- Rider requires opt-in (JetBrains Marketplace Approval Guidelines §2.2(d)), so Rider gets a persisted consent state
  (#1244). No other marketplace was found to require it.
- Opt-in elsewhere would yield too little data: the user base is small and a low opt-in rate could not support decisions.

Effective gate per client in the final release (every term must allow transmission):

| Client | Gate |
|---|---|
| Rider | persisted consent AND `REQNROLL_TELEMETRY_ENABLED` (#1244) |
| VS Code | `vscode.env.isTelemetryEnabled` AND `reqnroll.telemetry.enabled` AND `REQNROLL_TELEMETRY_ENABLED` (#1245) |
| Visual Studio | plugin Options-page setting AND `REQNROLL_TELEMETRY_ENABLED` (#1249) |

- `REQNROLL_TELEMETRY_ENABLED` is a veto only: it can turn telemetry off, never grant consent. `=0` stays an
  unconditional kill switch (CI depends on it, #1194).
- The user preference lives in an IDE setting, not an environment variable. The other `REQNROLL_*` telemetry variables
  (`REQNROLL_TELEMETRY_ENV`, `REQNROLL_DEBUG_TELEMETRY_CONNECTION_STRING`, `REQNROLL_TELEMETRY_DEBUG_LOG`,
  `REQNROLL_PERF_TELEMETRY_SAMPLE`, `REQNROLL_FEATURE_USAGE_FLUSH_INTERVAL_SECONDS`) are kept as developer/test-only
  controls.
- The LSP server always emits `telemetry/event` and does not read the flag; only the clients gate (drop events when
  disabled), so revoking consent takes effect immediately. Each client's gate needs a test at its receive point.
- **Visual Studio non-integration.** We deliberately do not read `TelemetrySession.IsOptedIn` / the VSCEIP setting. No
  marketplace rule requiring it was found, and it appears to govern data sent to Microsoft, not data sent to our own
  channel. This is a reading of public documents, not a Microsoft statement: the finding is "no requirement found".
- The optional local debug log (`REQNROLL_TELEMETRY_DEBUG_LOG`) is local-only and independent of consent.

Accepted cost: the clients differ in consent model, so the privacy docs (#1248) must state each client's behaviour.
Related: #1239, #758, #851, #862, #583, #1194. See [telemetry.md](telemetry.md).

## 8. Derived state carries the versions of its inputs; no CQRS restructuring

**Chosen:** every piece of per-document derived state (match set, tags, semantic-token cache entry) records a stamp of the
text, configuration and registry it was built from, and guarded stores drop a write older than what they hold.
**Rejected:** restructuring the handlers as commands and queries; fixing each stale-write path with its own ordering code;
comparing only the client's document version; an immutable snapshot of the whole match cache.

Why:

- The protocol and the MediatR pipeline already separate commands from queries. The actual defect was that the last
  writer won rather than the newest, which versioned read models fix without moving any handler.
- A per-path fix leaves the next writer free to reintroduce the race.
- The client's version does not exist for closed files and restarts when a file is reopened, so the server owns a
  per-document counter that outlives the open buffer.
- A snapshot of the whole cache would only help readers that add up over many documents, and those already end in a
  debounced code lens refresh.

Accepted cost: a write that is wrongly dropped leaves an entry stale until something else re-derives it, so the rule is
only safe while every content, registry and configuration change triggers a re-derivation. Closed files edited outside
the editor are not observed, so they are still picked up only at the next registry replacement.
See [derived-state-versioning.md](derived-state-versioning.md).

## 9. Records only where value equality is the meaning

**Chosen:** a type becomes a `record` or `readonly record struct` only when two instances with equal members should be
treated as the same thing. Types with identity, and value types whose equality depends on the domain, stay classes with
explicit equality.
**Rejected:** converting every immutable class to a record for immutability, `with` and synthesized equality.

The rules:

- **Small keys and stamps:** `readonly record struct` of primitives or strings, such as `BindingId`, `DerivationStamp`,
  `MatchSetKey` and `ProjectOwner`. When a string member is a path or URI, the key's equality must agree with every
  lookup and sweep over the same collection. Build a `FileKey` from it (`FileKey.FromPath` or `FileKey.FromUri`)
  once, when the key is built, and compare that in the key's own `Equals(T)` and `GetHashCode`; keep the supplied
  string for display and make it get-only so `with` cannot leave the cached `FileKey` stale. A sweep over the
  collection compares the `FileKey` too, rather than restating a string comparer. `FileKey` decodes file URIs,
  normalizes with `PathUtils.NormalizeForComparison` and compares case-insensitively, so every spelling of one
  file is one key; this also covers the sets, tuples and records that embed the key.
- **Immutable values:** `sealed record`, but only when every member is immutable and compares by value. `ScopeSpec` is
  the model. A member that is a collection, a delegate, `object`, a snapshot, a `SyntaxTree` or a `FileInfo` compares by
  reference, so the record is not value-equal in the way it looks.
- **Identity:** a class. This covers bindings, matches, registries, tree nodes and caches, such as
  `ProjectStepDefinitionBinding` and `StepBindingMatch`. Sets, `Distinct` and the reverse indexes rely on reference
  equality for these; a record would silently merge distinct instances that happen to be equal.
- **Domain-specific equality:** a class whose `Equals(object)` and `GetHashCode` (and `IEquatable<T>`, if it has
  one) are written together. For example, `SourceLocation` compares paths case-insensitively after normalizing them,
  and `GherkinRange` compares its snapshot by reference. Seal such classes, so a subclass cannot break symmetry.
- **No mutable state in a record.** A record that holds a mutable collection or a settable member is a class in
  disguise: `with` shares the mutable parts between the copy and the original.
- **Large content needs its own `ToString`.** A record that holds document text, a syntax tree or a child tree gets an
  explicit `ToString`. A record meant as a base declares it `sealed override`, otherwise each derived record
  synthesizes a new one that prints every member.
- **Comparisons that mean "the same instance" say so.** Use `ReferenceEquals` rather than `==` on a record, including
  the comparand of `ConcurrentDictionary.TryUpdate`, which uses the type's default equality.
- **Prefer `init` to `set`** on a class that is filled by an object initializer, unless a serializer needs the setter.
  Protocol DTOs and the connector's wire models keep their setters.

Why:

- Most immutable types here have identity, so synthesized value equality would change the meaning of `==`, sets and
  `Distinct` without any compiler warning.
- Synthesized equality compares members in declaration order with their own equality. That is wrong for paths, and slow
  for types that hold whole documents.
- The common failure mode for hand-written classes, an `Equals(T)` without `Equals(object)` and `GetHashCode`, is
  avoided by writing all three together rather than by switching to records.

Accepted cost: classes with explicit equality carry boilerplate that must be kept in step with their members, and are
reviewed by hand rather than generated.

Related: #1313, #1226.

## 10. No LSP configuration channel until a setting needs one

**Chosen:** settings reach the server as launch flags, environment variables, request parameters or project files.
The server uses no `initializationOptions`, `workspace/configuration` or `workspace/didChangeConfiguration`.
**Rejected:** a `reqnroll` settings section in every client now, ahead of any setting to carry.

Why:

- None of the settings the server reads is one a user changes while the server runs. The log levels are needed before
  the handshake, so they stay flags. Telemetry consent and feature toggles are acted on by the client alone. Formatting
  takes its editor values from the request and the rest from `.editorconfig` and `reqnroll.json`.
- Building the channel means code in three languages, and a Visual Studio interceptor, with nothing to send over it.
- Per #291, each IDE exposes diagnostics in its own idiomatic way; a shared settings schema is not a goal in itself.

When a setting does need it: one `reqnroll` section with the same schema in every client, sent in
`initializationOptions` and pushed in full with `workspace/didChangeConfiguration`. All three clients can push; Visual
Studio cannot answer `workspace/configuration` without an interceptor. The classification rule and the per-client
capabilities are in [ide-clients.md](ide-clients.md), section 7.

Related: #1279.
