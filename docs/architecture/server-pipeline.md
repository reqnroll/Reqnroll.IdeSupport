# Server Pipeline: Parsing, Matching and Internal Events

**Status:** Implemented. Describes the system as it is; verify against the source files named in each section.
**Audience:** Maintainers working on the Gherkin parse/match path, diagnostics fan-out, handlers, or anything that reacts to a binding or document change.

## 1. Purpose and scope

This document describes what happens inside the server between a document or binding change and the answers sent
to clients: the single-pass parse-and-match, the caches it fills, the internal MediatR events that fan out from it,
and the list of protocol handlers. Where the bindings themselves come from, see
[binding-discovery.md](binding-discovery.md). Which project a file belongs to is in
[workspace-and-membership.md](workspace-and-membership.md). How messages arrive and are registered is in
[server-protocol.md](server-protocol.md).

## 2. Overview

```mermaid
flowchart TB
    SYNC["TextDocumentSyncHandler<br/>didOpen / didChange / didClose"]
    PARSER["IdeSupportTagParser<br/>(parse + match, one AST walk)"]
    BUF["Document buffer<br/>IdeSupportTag[] per URI"]
    MATCH["Binding match service<br/>FeatureBindingMatchSet per URI"]
    REG["Binding registry<br/>(per project)"]
    MED{{"MediatR"}}
    DIAG["DiagnosticsPublishHandler"]
    TOK["SemanticTokensPushHandler<br/>(Visual Studio only)"]
    BRC["BindingRegistryChangedHandler"]
    CSD["CSharpDiagnosticsRegistryChangedHandler"]
    PULL["Pull handlers<br/>tokens, outline, folding, completion..."]

    SYNC -->|"sync"| PARSER
    PARSER --> BUF
    PARSER --> MATCH
    PARSER -.->|"reads"| REG
    SYNC -->|"publish"| MED
    MED -->|"MatchCacheChanged"| DIAG
    MED -->|"MatchCacheChanged"| TOK
    REG -->|"BindingRegistryReplaced / Patched"| MED
    MED -->|"BindingRegistryReplaced / Patched"| BRC
    MED -->|"BindingRegistryReplaced / Patched"| CSD
    BRC -->|"re-parse open features"| PARSER
    PULL --> BUF
    PULL --> MATCH
```

The model is **parse first, then fan out**. The sync handler stores the new text and hands the parse (parsing and
matching) to a per-URI slot in `IParseCoordinator`, so it does not hold OmniSharp's shared serial lane for the length
of a parse. Pull requests that have no refresh request of their own (`foldingRange`, `documentSymbol`) wait for
that slot (`WaitForReadyAsync`); the others are corrected by the refresh sent after the parse. Everything downstream
of the parse (diagnostics, token pushes, refreshes) is independent and dispatched asynchronously.

## 3. Flows

### 3.1 A `.feature` edit

```mermaid
sequenceDiagram
    participant C as Client
    participant S as TextDocumentSyncHandler
    participant F as FeatureDocumentReparser
    participant P as IdeSupportTagParser
    participant B as Document buffer + match service
    participant M as MediatR
    participant H as Five MatchCacheChanged handlers

    C->>S: textDocument/didChange
    S->>B: store the new text
    S->>F: schedule ReparseOpenDocumentAsync (IParseCoordinator, off the dispatch lane)
    S-->>C: return
    F->>P: parse whole file against the project's registry
    P-->>F: IdeSupportTag[] + match set
    F->>B: store both (one synchronous step)
    alt buffer moved on to a newer version during the parse
        F-->>F: drop, the newer edit's reparse publishes
    else
        F->>M: publish MatchCacheChangedNotification
        M->>H: DiagnosticsPublishHandler, SemanticTokensPushHandler (VS only),<br/>SemanticTokensRefreshHandler, InlayHintRefreshHandler, CodeLensRefreshHandler
        H-->>C: publishDiagnostics, reqnroll/semanticTokens, and refresh signals<br/>for semantic tokens, inlay hints and code lenses
    end
    C->>S: later pull requests
    S->>B: answer from cached tag tree (folding ranges and symbols wait for the scheduled parse first)
```

### 3.2 The binding registry changes

```mermaid
sequenceDiagram
    participant R as Roslyn discovery or Connector
    participant P as ConnectorBindingRegistryProvider
    participant RT as BindingRegistryProviderRouter
    participant M as MediatR
    participant H as BindingRegistryChangedHandler
    participant C as CSharpDiagnosticsRegistryChangedHandler
    participant T as IdeSupportTagParser

    R->>P: patch (one .cs file) or replace (full registry)
    P->>RT: BindingRegistryChanged event
    RT->>M: publish BindingRegistryReplacedNotification (Connector run)<br/>or BindingRegistryPatchedNotification (Roslyn patch)
    par re-match features
        M->>H: handle
        H->>T: re-parse each open .feature now; closed ones after the per-project rescan debounce (inline for Replaced)
        T-->>M: MatchCacheChangedNotification per file
    and re-validate C# bindings
        M->>C: handle
        C-->>C: push publishDiagnostics for open .cs of that project
    end
```

## 4. Glossary

| Term | Meaning here |
|---|---|
| **Tag tree** | `IdeSupportTag[]`: structural classification (keywords, tags, descriptions, doc strings, tables, parse errors) fused with step match results (`DefinedStep`, `UndefinedStep`, `StepParameter`, `ScenarioOutlinePlaceholder`). |
| **Document buffer** | Per-URI cache of the tag tree and the file's effective Gherkin dialect. It also holds the content generation of its text and the stamp of its tags. |
| **Match set** | `FeatureBindingMatchSet`: match results for a feature, kept in the binding match service. Carries the stamp of the inputs it was built from. |
| **Stamp** | `DerivationStamp`: the versions of the text, project configuration and binding registry one derivation read. Guarded stores drop a write whose stamp is out of date. See [derived-state-versioning.md](derived-state-versioning.md). |
| **Binding registry** | Per-project store of bindings. Replaced or patched by discovery. |
| **Protocol handler** | An OmniSharp class in `Features/<Capability>` that handles an incoming LSP message. |
| **Internal handler** | A MediatR notification handler in `Pipeline/` that performs downstream work. |
| **Sync-first** | The protocol handler does the first state write itself and publishes events for the rest. |
| **Syntax-tree cache** | `ICSharpSyntaxTreeCache`: self-validating Roslyn parse cache for C# files the server reads but does not buffer. |

## 5. Key classes

```mermaid
classDiagram
    class TextDocumentSyncHandler
    class GherkinDocumentTaggerService
    class IdeSupportTagParser
    class IBindingMatchService
    class ProjectBindingRegistry
    class ConnectorBindingRegistryProvider
    class BindingRegistryProviderRouter
    class ResilientMediator
    class DiagnosticsPublishHandler
    class BindingRegistryChangedHandler

    TextDocumentSyncHandler --> GherkinDocumentTaggerService
    GherkinDocumentTaggerService --> IdeSupportTagParser
    IdeSupportTagParser --> ProjectBindingRegistry : matches against
    GherkinDocumentTaggerService --> IBindingMatchService : stores match set
    ConnectorBindingRegistryProvider --> ProjectBindingRegistry : owns
    ConnectorBindingRegistryProvider --> BindingRegistryProviderRouter : BindingRegistryChanged
    BindingRegistryProviderRouter --> ResilientMediator : publishes
    ResilientMediator --> DiagnosticsPublishHandler
    ResilientMediator --> BindingRegistryChangedHandler
```

Protocol handlers (one class may serve several messages):

| Class | Messages |
|---|---|
| `TextDocumentSyncHandler` | `didOpen`, `didChange`, `didClose` for `.feature` and `.cs` |
| `WatchedFilesHandler` | `workspace/didChangeWatchedFiles` |
| `SemanticTokensHandler` | `semanticTokens/full`, `/delta` |
| `DefinitionHandler` | `textDocument/definition` |
| `CodeActionHandler` | `textDocument/codeAction` |
| `CompletionHandler` | `completion`, `completionItem/resolve` |
| `DocumentSymbolHandler` | `textDocument/documentSymbol` |
| `FoldingRangeHandler`, `DocumentLinkHandler`, `InlayHintHandler` | `foldingRange`, `documentLink` (clickable tags), `inlayHint`; statically declared capabilities |
| `FormattingHandler` | `formatting`, `rangeFormatting`, `onTypeFormatting` |
| `CommentToggleHandler` | `workspace/executeCommand` for `reqnroll.toggleComment` |
| `ReferencesHandler`, `FindStepUsagesHandler` | `textDocument/references` (from `.cs`), `reqnroll/findStepUsages` |
| `RenameHandler`, `RenameTargetsHandler` | `prepareRename`, `rename`, `reqnroll/selectRenameTarget`, `reqnroll/renameTargets` |
| `StepCodeLensHandler`, `HookCodeLensHandler`, `HookMatchCountCodeLensHandler`, `CodeLensResolveHandler` | `textDocument/codeLens` variants and `codeLens/resolve` (dispatched by a `kind` discriminator in `CodeLens.Data`) |

Rename helpers that are not handlers: `WorkspaceEditBuilder` (annotated `DocumentChanges` for clients that advertise
`changeAnnotationSupport`, else the legacy `Changes` map), `RenameChangeAnnotations` (annotation-id constants),
`CSharpAttributeLiteralResolver`, `RenameBindingResolver`, `NewNameReconciler`, and `RenamePostApplyCoordinator`
(pushes a real `workspace/applyEdit` for clients with `AppliesRenameResponseEditNatively`, then re-derives the match
sets of closed `.feature` files the edit touched from their post-rename text). See [../features/rename.md](../features/rename.md).

Internal notifications (all in `Pipeline/`). **Kind** follows the convention in section 6.6.

| Notification | Kind | Produced by | Consumed by |
|---|---|---|---|
| `MatchCacheChangedNotification` | effect | `FeatureDocumentReparser`, after an open document was re-parsed. It is reached from `TextDocumentSyncHandler`, `DocumentActivatedHandler`, `BindingRegistryChangedHandler` (through `ProjectFeatureFileReconciler`) and `ProjectConfigurationChangedHandler` (likewise) | `DiagnosticsPublishHandler`; `SemanticTokensPushHandler` (Visual Studio only); `SemanticTokensRefreshHandler`; `InlayHintRefreshHandler`; `CodeLensRefreshHandler` |
| `ClosedFileMatchCacheChangedNotification` | effect | `FeatureDocumentReparser.RescanClosedDocumentAsync`, after a closed file's match sets are rewritten from disk (`didClose`, or a watched-file creation or deletion of a feature file) | `CodeLensRefreshHandler` (debounced together with `MatchCacheChangedNotification`) |
| `BindingRegistryReplacedNotification` | effect | `BindingRegistryProviderRouter` after a Connector run | `BindingRegistryChangedHandler`; `CSharpDiagnosticsRegistryChangedHandler`; `ProjectTelemetryRelevanceHandler`; `ReqnrollProjectPresenceHandler` |
| `ProjectMembershipBaselineReceivedNotification` | cause | `MembershipIndex` when a baseline arrives for a registered project; `LspWorkspaceScopeManager` when the project registers after its baseline | `BindingRegistryChangedHandler` (same full reconcile as a replacement); `CSharpDiagnosticsRegistryChangedHandler`; `ProjectTelemetryRelevanceHandler` |
| `BindingRegistryPatchedNotification` | effect | `BindingRegistryProviderRouter` after a Roslyn per-file patch | `BindingRegistryChangedHandler`; `CSharpDiagnosticsRegistryChangedHandler`; `ProjectTelemetryRelevanceHandler` |
| `ProjectMembershipDeltaAppliedNotification` | cause | `MembershipIndex`, once per applied `reqnroll/projectFiles` delta, carrying the binding-role files it added and removed | `BindingRegistryChangedHandler` (discovers the added files' bindings and purges the removed files' ones, then reconciles the feature files of the project and of the projects that consume those files, which first drops the match sets of feature files that left the project); `CSharpDiagnosticsRegistryChangedHandler`; `ProjectTelemetryRelevanceHandler` |
| `ProjectConfigurationChangedNotification` | cause | `WatchedFilesHandler` when `reqnroll.json` or a sibling configuration file changes the configuration; `LspWorkspaceScopeManager` when a `reqnroll/projectLoaded` re-send shows changed configuration | `ProjectConfigurationChangedHandler` (bumps the config generation, then reconciles the project's feature files) |

`reqnroll/projectLoaded` and `reqnroll/projectFiles` are not MediatR notifications. Both are routed directly to
`ILspWorkspaceScopeManager`.

## 6. Behaviour and contracts

### 6.1 Parse and match in one pass

On `didOpen` and `didChange` the sync handler stores the text and schedules `FeatureDocumentReparser`, which runs
`IdeSupportTagParser`; that parses Gherkin and matches steps in a single AST walk. The resulting tag tree goes to
the document buffer and the match set to the binding match service, written together synchronously. Every later request for the document reads the cached tag tree and does not re-parse.
Because parse and match are not separate stages, there is no "parsed" event: `FeatureDocumentReparser` publishes
`MatchCacheChangedNotification` directly (and skips it when a newer edit replaced the buffer during the parse).

### 6.2 Registry changes

Both discovery sources converge on one path. On a `.cs` `didOpen`/`didChange`, `TextDocumentSyncHandler` calls
`ICSharpBindingDiscoveryService` directly (no extra notification hop). That patches the owning project's
`ConnectorBindingRegistryProvider`, which raises `BindingRegistryChanged`. `.cs` files that changed on disk, reported
through `workspace/didChangeWatchedFiles`, go through the same service in the background, which raises the event once
per project and notification (see [binding-discovery.md](binding-discovery.md)). A build detected through
`WatchedFilesHandler` raises the same event after the Connector refresh. `BindingRegistryChangedHandler` then
has `IProjectFeatureFileReconciler` re-parse every open feature file against the updated registry, atomically
replacing the tag tree and match set, and republish `MatchCacheChangedNotification` for each. The same reconciler
serves every other reason a project's feature files go stale: a project configuration change
(`ProjectConfigurationChangedHandler`) and an applied membership delta. None of them publishes a registry event to get it.
Every reconcile first drops the match sets of files the project's membership no longer lists
([derived-state-versioning.md](derived-state-versioning.md) §6.7).

`CSharpDiagnosticsRegistryChangedHandler` subscribes independently: on any change it re-pushes
`textDocument/publishDiagnostics` for every open `.cs` file owned by the affected project, reading each binding's
`Error` from the registry through `ICSharpDiagnosticsAggregator`. A membership delta discovers its added files without a
registry event, so `BindingRegistryChangedHandler` publishes the diagnostics of an added file that is open itself. The registry's change-detection gate compares
`Error` too, so a validity-only edit (for example removing `static` from a hook) raises a change on its own. Because
an invalid binding never matches a step, that edit also correctly refreshes "undefined step" diagnostics in `.feature`
files.

Both handlers, and anything else that asks which files belong to a project, use the `ProjectOwnership` extensions on
`ILspWorkspaceScopeManager`. Once the project's membership baseline has arrived the membership index decides, which
covers linked files outside the project folder. Before then a file belongs to the project when it is under the project
folder.

### 6.3 Stale results are dropped, not overwritten

Several writers fill the match cache and the buffer's tags at once: the parse after an edit, the closed-file scans after
a registry change, the rescan after `didClose`, the rename commit. Each records a stamp of the text, configuration and
registry it read, and a guarded store drops a write whose stamp is out of date. A tag set from a newer registry has a
newer stamp, so the semantic-token cache misses on its own and nothing evicts it. The rules, the invariants they depend
on and the limits are in [derived-state-versioning.md](derived-state-versioning.md).

### 6.4 C# syntax-tree cache

`ICSharpSyntaxTreeCache` serves the C#-facing consumers that read files the server does not buffer:
`ScenarioTestTargetResolver` (the generated `.feature.cs`) and `CSharpAttributeLiteralResolver` (rename). It has no
invalidation event; it validates on read, in two modes:

- **Disk mode** (`GetOrParseFromDisk`) for files with no known live text: freshness by last-write time, so a rebuild
  that regenerates the code-behind is picked up with no watcher.
- **Live-text mode** (`GetOrParse`) for callers that already hold the current text: freshness by comparing the text.

It is bounded by a small most-recently-used cap, since disk-only files have no "close" event to hook.

### 6.5 Error handling and atomicity

- If the Gherkin parser throws, the handler stores an empty AST with a single parse-error diagnostic covering the
  file and returns an empty token list. The buffer is never left partially updated.
- Handlers that write the document buffer or binding registry use an atomic store model: the new value is written in
  full or not at all, whatever the cancellation timing.
- A failed Connector run retains the last valid registry (Roslyn-derived bindings remain), logs, and warns the user
  with `window/showMessage`. It never clears the registry. See [binding-discovery.md](binding-discovery.md).

### 6.6 Internal event naming and contracts

Every internal MediatR notification is exactly one of three kinds. Its name and its XML doc say which.

| Kind | Meaning | Name pattern | Examples |
|---|---|---|---|
| **Cause** | An input changed: a file on disk, the project's configuration, its membership. The publisher doesn't know or decide what has to be recomputed. | `<Input><PastTenseVerb>Notification` | `ProjectConfigurationChangedNotification`, `ProjectMembershipBaselineReceivedNotification` |
| **Effect** | Derived state was rewritten, or is now stale. | `<DerivedState>{Changed\|Replaced\|Patched\|Stale}Notification` | `MatchCacheChangedNotification`, `BindingRegistryPatchedNotification` |
| **Command** | "Go and do X." | Not a notification. | A direct, awaited service call |

Rules:

1. **An effect is published only by the owner of the state it names.** The binding registry is announced by
   `BindingRegistryProviderRouter`, and the match cache by `FeatureDocumentReparser`. Another component that needs the
   same downstream work doesn't publish the owner's event to get it. It calls the shared step that does the work, or
   publishes its own cause.
2. **A notification means one thing.** If two producers mean different things, they get two notifications, even if
   the handlers end up doing the same work today. Handlers may subscribe to both.
3. **Commands are calls, not notifications.** A notification can have any number of handlers, run in an order the
   publisher doesn't control. Work that must happen exactly once, or before something else, is a method call the
   caller awaits.
4. **Handlers don't publish other internal notifications.** A handler that reacts to a cause does the work, or calls
   the component that does. Effects are published by that component, as in rule 1. Publishing a protocol message to
   the client (diagnostics, refresh requests) is not affected.
5. **The XML doc of every notification lists its producers** and says which kind it is. Each consumer is idempotent:
   handling the same notification twice leaves the same observable state as handling it once. "Observable" means what
   a client can see. Internal counters such as generations may still advance.
6. **Ordering between notifications is not a contract.** Code that publishes two notifications back to back must not
   rely on the first one's handlers having finished. Await a call instead (rule 3).

The `reqnroll/*` wire messages follow a separate convention. See
[../LSP-Protocol-Extensions.md §5](../LSP-Protocol-Extensions.md#5-naming-convention-for-reqnroll-methods).

## 7. Pitfalls and design decisions

1. **MediatR is for downstream fan-out only.** It keeps new internal handlers addable without touching protocol
   handlers, supports diagnostics aggregation from several independent services, and lets tests inject handlers. The
   price is a less linear call graph; the flows above exist to compensate. A move off OmniSharp would not touch
   parsing, discovery or matching, because those are insulated from the framework layer.
2. **Do not add a notification hop for `.cs` changes.** Going straight to `ICSharpBindingDiscoveryService` is
   deliberate. The registry-change events published by `BindingRegistryProviderRouter` are the single convergence
   point.
3. **Do not push C# diagnostics from the sync handler as well.** An earlier version did, to work around the registry
   change gate ignoring `Error`. With `Error` in the comparison one trigger suffices, and the direct push would be
   redundant.
4. **Interactive work must not wait on diagnostics.** The reason for sync-first: diagnostics may need to re-parse
   several open feature files, which should not block the response to the current request.
5. **The registry cache is the contract between discovery and everything else.** Do not read bindings from any other
   source in a feature.

## 8. Known limitations

- The call graph is less linear than direct calls; debugging a `didChange` crosses several handlers.
- `textDocument/codeAction` on `.cs` files (for example generating a step definition from a binding template) is
  feasible but not built. IDEs merge code actions from several servers, so a future one would appear beside the C#
  server's in the lightbulb menu without conflict.

## 9. Testing

| Layer | Where |
|---|---|
| Parser, tag tree, match set, formatting and other `LSP.Core` services | `tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests` |
| Handlers, pipeline handlers, debouncers | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests` |
| Whole pipeline through a simulated client over stdio | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs` |
