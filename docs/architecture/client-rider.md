# Rider Client

**Status:** Implemented. Describes the system as it is; verify against `src/Rider`.
**Audience:** Maintainers working on the Rider plugin.

## 1. Purpose and scope

A **Kotlin-only** IntelliJ Platform plugin (`src/Rider`) that runs the server inside Rider through the platform's
built-in generic LSP client (`com.intellij.platform.lsp.api`). There is no ReSharper/.NET-backend half and no MSBuild
step in its own build. The plugin adds Kotlin glue only where the generic client has no consumer for a capability, where a
feature needs a bespoke `reqnroll/*` message, or where a platform action excludes `.feature` files. For the other
clients and the per-feature tiers, see [ide-clients.md](ide-clients.md).

## 2. Overview

```mermaid
flowchart LR
    subgraph Plugin["Reqnroll Rider plugin"]
        DESC["ReqnrollLspServerDescriptor<br/>(+ custom Lsp4j client)"]
        SEND["ReqnrollRequestSender<br/>ReqnrollNotificationSender"]
        SYNC["Project/file/document sync<br/>(postStartupActivity)"]
        UI["CodeVision providers<br/>inlay, folding, tag-link controllers<br/>actions, typed handlers"]
        RUN["RunTestRunner<br/>(dotnet test)"]
    end
    GEN["Rider generic LSP client"]
    SRV["Server<br/>server/&lt;rid&gt;/..."]
    BE["Rider backend project model"]

    DESC --> GEN
    GEN <-->|"stdio, --ide rider"| SRV
    BE --> SYNC --> SEND --> SRV
    UI --> SEND
    RUN --> SEND
```

## 3. Flows

```mermaid
sequenceDiagram
    participant R as Rider
    participant P as Plugin (postStartupActivity)
    participant D as ReqnrollLspServerDescriptor
    participant S as Server

    R->>P: project opened
    P->>D: LspServerSupportProvider starts the server
    D->>S: launch (--ide rider --log-level Verbose|Warning), stdio
    S-->>D: initialize result
    P->>S: reqnroll/projectLoaded and projectFiles (from backend project model)
    P->>S: reqnroll/documentActivated on editor activation
    R->>P: editor opens .feature
    P->>S: textDocument/codeLens, inlayHint, foldingRange (direct requests)
    S-->>P: results rendered via CodeVision / inlayModel / foldingModel
```

## 4. Glossary

| Term | Meaning here |
|---|---|
| **CodeVision** | IntelliJ's inline lens extension point (`codeInsight.codeVisionProvider`). |
| **PSI** | IntelliJ's parsed-tree model. `.feature` has none (no `ParserDefinition`), which rules out PSI-based extension points. |
| **`lsp4jServerClass`** | The descriptor override that adds `reqnroll/*` methods to the standard `LanguageServer` interface. |
| **Dev sandbox** | A JVM started via `./gradlew runIde` (system property `reqnroll.devSandbox`). |
| **RID** | Runtime identifier of the bundled server build. |

## 5. Key classes

| Class | Purpose |
|---|---|
| `ReqnrollLspServerDescriptor` | Launch command, supported files (`.feature`, `.cs`), `lspGoToDefinitionSupport`, `lspSemanticTokensSupport`, `lspFormattingSupport`, the custom `lsp4jServerClass`, and `clientCapabilities` overrides advertising refresh and dynamic-registration support the platform default omits. |
| `ReqnrollLspServerSupportProvider`, `ReqnrollServerPathResolver` | Registration with the generic client; resolves the bundled server relative to the plugin's install directory. |
| `ReqnrollRequestSender` | Sends custom requests (`findStepUsages`, `findUnusedStepDefinitions`, `findHooks`, test outcome and target requests) and the standard `codeLens`, `inlayHint`, `onTypeFormatting`, `foldingRange`, and `workspace/executeCommand` (`reqnroll.toggleComment`) requests. |
| `ReqnrollNotificationSender` | Sends `projectLoaded`, `projectUnloaded`, `projectFiles`, `documentActivated`. |
| `ReqnrollRunnableProjectsListener`, `ReqnrollProjectFilesSync`, `ReqnrollDocumentActivationSync`, `ReqnrollProjectBaseline`, `ReqnrollLspServerReadiness` | Project, membership and activation sync from Rider's backend project model. |
| `ReqnrollCodeLensRefreshInterceptor`, `ReqnrollInlayHintRefreshInterceptor` | Wrap the platform's notification handler so refresh requests also refresh CodeVision and inlay hints. |
| `ReqnrollSemanticTokensSupport` | A `TextAttributesKey` per `reqnroll.*` legend name (the platform default maps only about 23 standard names). |
| `StepUsagesCodeVisionProvider`, `HookCodeVisionProvider`, `StepHooksCodeVisionProvider`, `RunTestCodeVisionProvider` | The lenses; `HookLensSupport` holds shared logic. |
| `ReqnrollFeatureInlayHintsController`, `ReqnrollFeatureFoldingController`, `ReqnrollFeatureTagLinkController` | `editorFactoryListener`s that call the standard requests directly and render with `Editor.inlayModel`, `foldingModel` and tag links. |
| `ReqnrollFeatureOnTypeFormattingHandler`, `ReqnrollFeatureCompletionAutoPopupHandler` | `typedHandler`s: `\|`-triggered table realignment; auto-popup completion. |
| `FindStepUsagesAction`, `FindUnusedStepDefinitionsAction`, `GoToHooksAction`, `ReqnrollResultPopup` | Tools-menu and editor-context actions with a shared chooser popup. |
| `RenameFeatureStepAction`, `RenameCSharpStepAction`, `FeatureStepRenameElementAction`, `RenameStepRunner`, `RenameWorkspaceEditApplier` | Step rename (`.feature`: context menu, and the platform Rename via `FeatureStepRenameElementAction`, which wraps `RenameElement`; `.cs` context-menu only). |
| `ReqnrollCommentByLineCommentAction` | Overrides the platform's `CommentByLineComment` action by ID. |
| `ReqnrollGoToDefinitionAction`, `ReqnrollGoToDefinitionPromoter` | Make F12 / Ctrl+B / Ctrl+click reach the server on Rider 2026.2+. |
| `RunTestRunner`, `DotnetTestModeDetector`, `DotnetTestModeStrategy`, `RunOutcomeCollector`, `RunLensSupport`, `FailedStepGutterMarks` | Run lens and execution: orchestration, `dotnet test` mode detection, per-mode command line and result, server/TRX outcome collection; see [../Test-Runner-Integration-Design.md](../Test-Runner-Integration-Design.md). |
| `StepIntoStepDefinitionAction`, `StepIntoStepDefinitionInstaller`, `StepDefinitionBodyLocator` | Step Into from a stopped `.feature` step: runs to the step definition's body; see [../Archive/Rider-Feature-Breakpoints-Plan.md](../Archive/Rider-Feature-Breakpoints-Plan.md) §4. |
| `ReqnrollToggleFeatureInlayHintsAction` | "Show Feature Inlay Hints" toggle. |
| `ReqnrollDebugLogger` | File logging gated on the dev-sandbox property. |

## 6. Behaviour and contracts

**Module dependencies** are `com.intellij.modules.rider` and `com.intellij.modules.platform`. `com.intellij.modules.lsp`
is not a registered module in Rider's distribution (requiring it fails with "no such plugin found"); the
`com.intellij.platform.lsp.api.*` classes are in the core artifact.

**Server launch.** `--ide rider --log-level <Verbose|Warning>`: `Verbose` only when started via `./gradlew runIde`,
`Warning` for an installed plugin. The packaged plugin bundles all six RIDs and picks the right one at runtime.

**Build.** Pure Gradle (`org.jetbrains.intellij.platform` plugin, Kotlin/JVM, JDK 21 toolchain). The server is a
prebuilt artifact. Local dev: the `publishServer` task runs `dotnet publish` for the host OS only. CI:
`-PlspServerBuildDir=<dir>` skips it and `prepareSandbox` copies the server builds that `test-lsp.yml` already
produced, so Gradle never invokes `dotnet`. Key tasks: `buildPlugin`, `verifyPlugin` (the plugin ID deliberately avoids
the substring "rider", which the Verifier rejects), `runIde`, `test`. Test logger and MTP reporter bundles are handled
the same way (`publishTestLogger`).

**Compatibility.** One Rider release, set by `riderSdkVersion` in `gradle.properties` (2026.3.0.2, so builds 263 to
263.*). The Kotlin code is compiled and tested against it and `verifyPlugin` checks only it; the backend module, which
every build bundles, is compiled against the same release's SDK.

**Extension points used:** `platform.lsp.serverSupportProvider`, `fileType`, three `postStartupActivity` sync
listeners plus lifecycle and telemetry activities, `codeInsight.codeVisionProvider` (×4), `editorFactoryListener` (×3),
`typedHandler` (×2), `actionPromoter`, a `Reqnroll` tool window, and actions (`overrides="true"` for
`CommentByLineComment`).

## 7. Pitfalls and design decisions

1. **No PSI.** `.feature` has no `ParserDefinition`. A declarative inlay provider registered for it was silently never
   invoked, and `RunLineMarkerContributor` is inherently PSI-based. Hence hand-managed `Editor` models and
   `CodeVisionProvider`s, which operate on offsets. Because of that lenses render inline, not as gutter icons.
2. **Go to Definition needs no PSI bridge**: `lspGoToDefinitionSupport = true` suffices. The one exception is Rider
   2026.2+, where F12, Ctrl+B and Ctrl+click route through a backend-delegating action that never reaches the LSP
   definition support for Gherkin; the promoter plus action fix that, and menu navigation always worked.
3. **The comment action hardcodes its handler** and gates on the language's commenter, so an `EditorActionHandler`
   decoration is never consulted. Override the action by ID instead; every keymap binds its shortcuts to that ID.
4. **Rider has no native rename bridge for LSP** (no rename customisation exists on the descriptor), and the server
   pushes `workspace/applyEdit` for rename only to clients with `AppliesRenameResponseEditNatively`. So
   `RenameWorkspaceEditApplier` applies the returned `WorkspaceEdit` locally inside one write command. A
   server-initiated `workspace/applyEdit`, as the comment toggle uses, is applied natively by the platform's `Lsp4jClient`.
5. **Send the same TFM in `projectFiles` as in `projectLoaded`.** A mismatch silently degrades every per-project query to
   folder scanning.
6. **Shared projects need explicit handling.** Rider's baseline is a project-folder walk, so it reads imported
   `.projitems` directly and sends no delta for a file added to a shared project.
7. **Native Unit Tests window presence is out of reach** from the JVM; see the test runner doc. The plugin's
   backend module provides it instead: `FeatureTestGutterStage` adds Rider's own test gutter marks
   (an internal highlighting type, created by reflection and checked against the pinned SDK by
   `RiderSdkContractTests`) for the tests discovered in `.feature.cs`, mapped to
   lines through `#line` directives and the position of each outline row attribute (`GeneratedTestLines`). The backend daemon only
   runs on `.feature` because `plugin.xml`'s `rd.languageAssociation` associates the `Gherkin` frontend language
   with the backend's `REQNROLL_FEATURE`. The Run lens then keeps only Rule lines
   (`BackendTestGutterMarks`). Rider's runners ignore runsettings loggers, so the bundled test logger never sees
   a run started from those marks. The backend's `FeatureTestResultReporter` sends Rider's own results to the
   server's outcome listener instead, and `GutterRunOutcomes` applies them to the failed-step marks on the
   `changed` push (see the outcomes pipeline doc).
8. **The plugin ID must not contain "rider".**
9. **Native lenses ignore `workspace/codeLens/refresh` (Rider 2026.2+).** The platform caches each file's lenses
   and asks the server again only when the project's PSI modification count has changed; its refresh handler does
   not clear that cache (the inlay hint refresh does). Without an edit, lenses requested before binding discovery
   stay empty (no hook lenses on the first file opened). `NativeLensRefreshService` therefore answers each
   (debounced) refresh with `PsiManager.dropPsiCaches()`, which bumps the count, and a CodeVision recompute.
   The cache also moves lenses with edits while their command arguments keep the server's line numbers, so a click
   on a stale lens lands on the wrong line (a step-hooks lens shows the scenario's hooks):
   `ReqnrollLspCommandsSupport` re-requests the file's lenses on each click and runs the lens the clicked one now
   corresponds to (`StaleLensCommandResolver`), and `EditorLensRefresh` names the platform's
   `LspCodeVisionProvider` in every invalidation it sends, since a signal for this plugin's providers alone can
   cancel the platform's recompute in progress.
10. **Rider's Step Into cannot reach a step definition** from a `.feature` step (it steps over the step, or into
    Reqnroll's `ExecutionEngine` with external source debugging on). `StepIntoStepDefinitionAction` wraps the
    registered `StepInto` action (Rider's own, which it registers at startup), so the toolbar button, the Run menu
    and every keymap reach it. From a `.feature` line it runs to the definition's body; anywhere else it is Rider's
    Step Into. Competing for the shortcuts alone left the toolbar and menu on Rider's Step Into.

## 8. Known limitations

- Rule lines have no Debug action and no native Unit Tests tool window presence (Rider has no Rule test element),
  so they keep the `dotnet test` Run lens; Feature, Scenario and Examples-row lines have both through Rider's test
  gutter marks. Runs started from the gutter reach the failed-step marks through the backend's
  reporter (not yet checked live). A multi-target project reports each result under its own target framework's
  output, while the editor looks up the first, so results of the other targets are not shown.
- Rider before 2025.3 has no outline (the native Structure view renders the standard `documentSymbol` response from
  2025.3).
- Lenses are inline, not gutter icons.
- A `.feature` breakpoint on a Background step stops in one scenario only. Reqnroll 3 copies Background steps into
  each scenario method, and Rider binds a line to a single method. Break in the step definition instead; see
  [../Archive/Rider-Feature-Breakpoints-Plan.md](../Archive/Rider-Feature-Breakpoints-Plan.md) §12.

## 9. Testing

| Layer | Where |
|---|---|
| Unit tests (JUnit5 / `kotlin.test`) | `src/Rider/src/test`, run with `./gradlew test` |
| Live | `./gradlew runIde` sandbox, or the devcontainer (WSLg) for locked-down workstations; `src/Rider/CONTRIBUTING.md` |
