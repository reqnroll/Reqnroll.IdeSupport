# Complexity Hot Spots — Reqnroll.IdeSupport

**Status:** Reference (point-in-time measurement). The code wins if it disagrees. File sizes, method complexity
(§2, §4, §9), the breadth count (§5) and the comment references (§7) were measured on 2026-12-03. Coupling (§6) and
per-IDE gating (§8) were last measured on 2026-10-18 and were not re-measured.
**Scope:** C# under `src/LSP`, `src/Core` and `src/VisualStudio`; TypeScript under `src/VSCode/src`
(excluding `src/VSCode/src/test`); Kotlin under `src/Rider/src/main`. Generated files (`obj/`, `bin/`,
`*.Designer.cs`, `*.g.cs`, `*.d.ts`) are excluded. Only files tracked by git are measured.

---

## 1. Method

Complexity is **measured, not estimated**. Five passes run over every file in scope:

1. **File size**: lines per file, counted as the number of newline characters plus one (so a file that ends
   with a newline counts one more line than an editor shows).
2. **Per-method cyclomatic proxy and length**: decision points are counted per method after comments
   and string literals are blanked out. A method runs from its declaration to the start of the next
   declaration (method or type). LOC is the number of non-blank lines in that span after comments are
   blanked, so comment-only lines are not counted. The proxy is 1 plus the count of:
   - C#: `if` `while` `for` `foreach` `case` `catch` `&&` `||` `??`
   - TypeScript: `if` `while` `for` `case` `catch` `&&` `||` `??`
   - Kotlin: `if` `while` `for` `catch` `&&` `||` `?:`, plus one per non-`else` `when` branch arrow
3. **Coupling**: the number of constructor parameters per class (Kotlin and C# primary constructors
   included). Records and Kotlin `data class`es are left out because they are value carriers, not
   collaborators.
4. **Comment hygiene**: per file, the number of issue/PR references (`#123`, `issue 123`, `PR 123`)
   inside comments.
5. **Per-IDE gating in the server**: where the server compares IDE identity or reads an
   `IdeBehaviours` flag, counted in code only (comments are excluded).

The stripper understands C# verbatim (`@"…"`), interpolated, raw (`"""…"""`) and char literals,
Kotlin triple-quoted strings, and TypeScript template literals.

The 2026-12-03 numbers come from a script that implements passes 1, 2 and 4 as described above (written for the
2026.3 pre-release audit). Its TypeScript and Kotlin declaration patterns differ from the tool used on 2026-10-18,
and that tool counted LOC differently, so method counts and LOC in this document are **not comparable** with
earlier versions of it. Compare a method with itself only within one measurement.

### 1.1 Measurement pitfalls

- **Do not bound methods by brace matching.** A brace matcher with naive string stripping overran a
  hand-written lexer's literal-heavy code and reported a 53-line method as 307 lines. Bounding by the
  next declaration avoids this.
- **Local functions, inline lambdas and unusual return types move the boundaries.** In C#, a `static` local
  function looks like a member declaration, so `Program.ConfigureServer` is reported as a 104-line `Describe`.
  In TypeScript, `registerCommand('…', async () => {` inside `activateCore` looks like a method. A return type
  written with `global::` hides a declaration, so the constructors of `HookMatchCountCodeLensHandler` (CX 24) and
  `StepCodeLensHandler` (CX 20) absorb their `HandleAsync` methods. Check any outlier against the language
  server's symbol span (Serena `find_symbol`). The figures for `ConfigureServer`, `activateCore` and the two
  `HandleAsync` methods below come from that check, and the two constructor artefacts are left out of §2.
- **`??` and `?:` inflate the proxy for defaulting code.** Read the method before you rank it.

---

## 2. Overall shape

Measured 2026-12-03.

| Area | Files | Lines | Methods | CX > 20 | CX ≥ 15 | Methods ≥ 100 LOC | Files ≥ 500 lines |
|---|---|---|---|---|---|---|---|
| `src/LSP` | 428 | 42,901 | 1,701 | 1 | 8 | 4 | 9 |
| `src/Core` | 110 | 8,274 | 380 | 0 | 3 | 0 | 0 |
| `src/VisualStudio` | 243 | 28,108 | 1,103 | 0 | 4 | 2 | 5 |
| `src/VSCode/src` | 57 | 8,113 | 231 | 0 | 3 | 2 | 2 |
| `src/Rider/src/main` | 125 | 12,085 | 649 | 0 | 6 | 0 | 1 |
| **Total** | **963** | **99,481** | **4,064** | **1** | **24** | **8** | **17** |

**One method in the whole product exceeds CX 20**: `StepExpressionParameters.SlotLengthAt` at CX 21 (§4).
**One file exceeds 1,000 lines**: `LspServerConnectionService.cs` (Visual Studio) at 1,055. Splitting it is tracked
in [#1533](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1533). The next largest is `VsUtils.cs` at 960.
Method-level complexity is not the main problem.

The difficulty for a new contributor comes from **breadth**: one feature is spread across many files, in three
languages (§5).

---

## 3. Status of the 2026-09-03 findings

As measured on 2026-10-18, with that measurement's LOC counting.

| Previous finding | Where it ended up |
|---|---|
| `StepDefinitionFileBuilder` hand-rolled C# lexer (CX 32) | Replaced with Roslyn. `MaskLiteralsAndComments` is gone and `AppendToFile` is CX 6 / 37 LOC |
| `LspInterceptingPipe` god class (1,042 lines) | 418 lines. The frame codec (`LspFrameCodec`), correlation (`LspRequestCorrelator`), routing (`VsSessionRouter`) and pumps (`VsToServerPump`, `ServerToVsPump`) are separate types |
| `CodeActionHandler.Handle` (179 LOC, CX 20) | 28 LOC, CX 3. `StepDefinitionTargetResolver` and the action builders took the work, and the class now has 11 constructor dependencies (§6) |
| `RenameHandler.HandlePrepareRenameAsync` (143 LOC, CX 17) | 49 LOC, CX 9 |
| `RunTestOutcomeBridge.TryGetOutcomeAsync` (CX 30) | 21 LOC, CX 5. The reflection work moved into `GetOrCreateProxyAsync` (§4) |
| `FeatureStepTextBuilder.TryBuildViaRegex` (CX 27) | 20 LOC, CX 7 |
| `BindingRegistryChangedHandler.RediscoverCsFilesAsync` (103 LOC, CX 16) | 35 LOC, CX 4. File selection moved to `CsFileReconciliationSelector.Collect` (CX 13) |
| `SemanticTokensService.Encode` (134 LOC) | Split into `CollectOrderedEntries`, `ResolveOverlaps` and `DeltaEncode` |
| `TestOutcomeTcpListener.HandleConnectionAsync` (CX 33) | Split: the connection lifecycle moved into `TestRunConnection` (`OnHello` / `OnMessage` / `OnClosed`, with a `ConnectionPhase` enum), unit-tested without a socket (`TestRunConnectionTests`). On 2026-12-03 the listener method is CX 10 / 44 LOC and `OnHello` CX 7 |
| Rider `RunTestRunner.kt` (767 lines; `run` CX 20, `runDotnetTest` CX 16) | Split into `RunTestRunner`, `DotnetTestModeDetector`, `DotnetTestModeStrategy` and `RunOutcomeCollector`. On 2026-12-03 `run` is CX 8 and `runDotnetTest` CX 6 |

---

## 4. Method-level hot spots now

Measured 2026-12-03. Every method at CX 17 or above, plus the CX 15–16 methods worth a note. None is a clear
decomposition candidate; they are listed so a reviewer knows they were looked at.

| Method | LOC | CX | Assessment |
|---|---|---|---|
| `StepExpressionParameters.SlotLengthAt` (`LSP.Core/Rename/StepExpressionParameters.cs:41`) | 29 | **21** | Cucumber-expression slot scanning, including optional text. The only method in the product above CX 20. Short enough to read; it needs good tests rather than a split |
| `RunTestOutcomeBridge.GetOrCreateProxyAsync` (VSSDK `RunTestCodeLens/RunTestOutcomeBridge.cs:137`) | 57 | 20 | **Mostly essential.** Reflection interop against `internal` VS test-window types, with a "never throws" contract, so every reflection step needs a defensive check. Leave it as is |
| `CrashReport.ParseCore` (`Core/…/Telemetry/CrashReport.cs:177`), Rider `ServerCrashReport.parseCore`, VS Code `serverCrashReport.ts` `parse` | 69 / 41 / 50 | 20 / 19 / 18 | The same stderr crash-report parser in three languages, one per client, because each parses the output of the process it launched. Keeping them in agreement is tracked in [#1534](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1534) |
| `TestOutcomePersistence.ReadFile` (`LSP.Core/TestOutcomes/TestOutcomePersistence.cs:188`) | 46 | 19 | Reads the persisted outcome file: a format-version check, then validation of each entry. Dense but local |
| `MethodIdentityMatcher.TryRenderType` (`LSP.Core/Bindings/MethodIdentityMatcher.cs:116`) | 56 | 18 | Renders a type name for binding method identity; one branch per type shape |
| `FindHooksHandler.HandleAsync` (`LSP.Server/Features/Definition/FindHooksHandler.cs:53`) | 65 | 17 | Context level and scope filtering for Go to Hooks |
| `GherkinSemanticClassifierProvider.UnchangedEnds` (VS) | 20 | 17 | Edit arithmetic for moving stored tokens through a buffer change |
| Rider `LspRequestResult.map`, `ReqnrollLspCommandsSupport.parseLensCommand`, `RunLensSupport.computeEntries`, `StepIntoStepDefinitionAction.actionPerformed`, `StepDefinitionBodyLocator.skipTrivia` | 13–47 | 15–17 | Short methods; `map` is a 17-line `when` |
| `HookMatchCountCodeLensHandler.HandleAsync`, `StepCodeLensHandler.HandleAsync` | 69 / 63 | 14 / 12 | Measured on the symbol span. The script reports them as constructors of CX 24 and CX 20 (§1.1) |

Other methods at CX 15–16: `StepLiteralIndex.ExtractLiteralSegments`, `CSharpBindingDiscoveryService.UpdateFromSourceAsync`,
`FeatureTagIndex.GetFileTagsAsync`, `DocumentationCommentIdBuilder.TryAppendTypeSig`, VS
`FormatDocumentCommandFilter.Exec` and `GherkinDropdownBarClient.RefreshAsync`, VS Code `parseLspTraceMessage` and
`compareVersions`, and the two package detectors (§9).

**Long, low-branch methods.** These are worth knowing about but are not complexity problems:
`LspServerConnectionService.StartAsync` (VS, 124 LOC, CX 14), `ConnectorBindingRegistryProvider.RunDiscoveryCoreAsync`
(117 / 10), `RenameStepCommand.ExecuteCommandAsync` (VS, 115 / 14), VS Code `mtpProjectStubs.ts`
`detectReqnrollUsage` (113 / 14), `RenameHandler.HandleRenameAsync` (106 / 13).

**VS Code `activateCore`** (`src/VSCode/src/extension.ts:197`) spans 395 lines (237 LOC) with CX 27. The CX is
spread over 12 inline `registerCommand` handlers and the client setup around them. Handlers that grow past a few
lines should move to `src/VSCode/src/commands/`, which already holds `renameStep.ts`, `stepCodeLens.ts` and
`hookCodeLens.ts`.

---

## 5. Breadth: one feature, many files

Measured 2026-12-03. File count by path name across all five areas. This undercounts, because helpers whose path
does not contain the keyword are missed.

| Path contains | Files | Lines | Server (`src/LSP`) | VS | VS Code | Rider | `src/Core` |
|---|---|---|---|---|---|---|---|
| `telemetry` | 86 | 8,058 | 2,164 | 1,150 | 1,232 | 1,378 | 2,134 |
| `codelens` | 52 | 6,080 | 1,023 | **4,443** | 511 | 103 | — |
| `definition` | 58 | 5,940 | 3,526 | 1,421 | 264 | 729 | — |
| `rename` | 33 | 5,348 | 3,783 | 546 | 384 | 635 | — |
| `testoutcome` | 33 | 4,594 | 1,930 | 735 | 1,628 | — | 301 |
| `hook` | 38 | 3,214 | 1,125 | 1,465 | 179 | 384 | 61 |

What this means for a contributor:

- **Rename** is the deepest server feature. `Features/Rename` holds 16 files and 2,939 lines, and
  `LSP.Core/Rename` adds 6 files and 844 lines. Each client then adds its own two-step "pick a target,
  then apply" flow. `RenameHandler.cs` is 800 lines, and its constructor takes 15 parameters (3 of them optional; 13 when §6 was measured).
  [features/rename.md](../features/rename.md) is the map across server and clients. Read it before
  changing any one piece.
- **The largest server file is `StepDefinitionFileParser.cs`** (`LSP.Core/Parsing/CSharp`, 853 lines), the
  Roslyn-based parser that finds step-definition and hook bindings in a `.cs` file as the user edits it.
- **CodeLens is mostly Visual Studio code.** 4,443 of 6,080 lines are VS-side. VS renders `.feature`
  lenses through the classic `Language.CodeLens` data-point API (`VSSDKIntegration/*CodeLens/`)
  rather than the LSP lens, so each lens kind (step, hook, run-test) has a provider, data point,
  callback listener and result cache, over one shared line tagger. That is a structural cost of the VS API, not
  accidental duplication. [features/hooks-and-lenses.md](../features/hooks-and-lenses.md) describes
  the shape.
- **Telemetry** touches every area because each client has its own transmitter
  (`TelemetryTransmitter.cs`, `RiderTelemetryTransmitter.kt`, `telemetry.ts`) over the shared event
  catalogue in `src/Core`.

The largest files: `LspServerConnectionService.cs` (1,055), `VsUtils.cs` (960), `StepDefinitionFileParser.cs` (853),
`RenameHandler.cs` (800), `VsProjectEventMonitor.cs` (783), `Program.cs` (692), `ConnectorBindingRegistryProvider.cs`
(661), `BindingMatchService.cs` (610), `extension.ts` (607). The largest Rider file is `ReqnrollRequestSender.kt`
(509).

---

## 6. Coupling

Measured 2026-10-18; not re-measured. Constructor dependencies, records and data classes excluded:

| Deps | C# classes | Kotlin | TypeScript |
|---|---|---|---|
| ≥ 10 | 6 | 0 | 0 |
| 7–9 | 24 | 0 | 0 |
| 5–6 | 39 | 3 | 1 |
| **< 5** | **268** | **21** | **11** |

80% of C# classes take fewer than 5 dependencies. The Kotlin plugin takes its collaborators from
`getInstance(project)` / `service<…>()` lookups rather than constructors, so its column understates coupling.

| Class | Deps | Note |
|---|---|---|
| `RenameHandler` | 13 | Rename breadth (§5) |
| `BindingRegistryChangedHandler` | 13 | One class still implements `INotificationHandler` for all three registry notifications |
| `ReqnrollLanguageClient` (VS) | 12 | The VS composition root for the language client |
| `CodeActionHandler` | 11 | Decomposing `Handle` moved work into injected collaborators. That is the expected trade: smaller methods for a wider constructor |
| `CompletionHandler` | 11 | |
| `TextDocumentSyncHandler` | 10 | |

The next tier (7–9) includes several positional value types that are not records
(`StepUsageLocation`, `VsWizardContext`, `ProjectStepDefinitionBinding`, `StepBindingMatch`, the
Gherkin AST nodes). Ignore those. Coupling is a lagging indicator, and no standalone action is proposed.

---

## 7. Comment hygiene: issue numbers in code

[docs/README.md](../README.md) bans issue numbers and history narrative from documentation, and the code
comments have since been cleaned to the same rule. On 2026-12-03 the comments in scope contain **no** issue or PR references. The only
matches are four examples of the `#123` syntax in `MarkDownTextBlock.cs` (Visual Studio wizards), which turns such
references in Markdown into links. On 2026-10-18 there were 1,416 references in 446 of 858 files.

Log messages and other string literals are not comments and are not counted.

Nothing stops new references from being added: no analyzer or CI check rejects them yet.

---

## 8. Per-IDE gating in the server

Measured 2026-10-18; not re-measured. The server was in good shape here. IDE identity is resolved once, and
features read capability flags rather than asking "is this Visual Studio?".

```mermaid
flowchart LR
    A["--ide argument<br/>or clientInfo.name"] --> B["ClientIdeContext<br/>(MapClientInfoNameToIde)"]
    B --> C["IdeBehavioursResolver<br/>the only IDE-identity switch"]
    C --> D["IdeBehaviours<br/>capability flags"]
    D --> E["read sites<br/>in server files"]
```

**IDE identity is compared in only three places:** `ClientIdeContext.MapClientInfoNameToIde`
(normalizes the client name), `IdeBehavioursResolver` (the single switch that builds the flags), and
`IdeLogPrefix` (log-file prefix only). No `IsVisualStudio` / `IsRider` / `IsVsCode` checks remain in
`src/LSP` or `src/Core`.

| `IdeBehaviours` flag | Read sites (production code, 2026-10-18) |
|---|---|
| `SupportsCodeLensResolve` | 10: `HookMatchCountCodeLensHandler` (5), `StepCodeLensHandler` (3), `Program`, `ClientIdeContext` |
| `RequiresPushedSemanticTokens` | 2: `Program`, `SemanticTokensPushHandler` |
| `AppliesRenameResponseEditNatively` | 2: `RenameHandler`, `RenamePostApplyCoordinator` |
| `RejectsEmptyTriggerCompletion` | 1: `CompletionHandler` |
| `RequestsCompletionAfterDeletion` | 1: `CompletionHandler` |
| `UsesCustomCodeLensRefresh` | 1: `CodeLensRefreshRequester` |
| `HonorsShowDocumentRequests` | 1: `DefineStepsTriggeredHandler` |
| `NavigatesStepsViaFindStepDefinitions` | 1: `DefinitionHandler` |

Flags added since then (for example `SortsCodeActionsByPriorityThenTitle`) are not in this table.

Findings:

- `SupportsCodeLensResolve` is read five times inside one handler. A single "resolve now or defer"
  helper on the handler would make the VS/non-VS lens difference visible in one place.

---

## 9. Explicitly not flagged

A length-only metric would flag these. They are recorded because "we looked and decided no" is more
useful to a future reader than silence. Measured 2026-12-03.

| Item | Measurement | Why it is fine |
|---|---|---|
| `Program.ConfigureServer` (`Hosting/Program.cs:263`) | 374 lines (176 LOC), **CX 3** | A declarative registration manifest. Its 12 `Apply…Capability` local functions each set one capability on the initialize response. New capabilities should keep using the local-function pattern rather than inline blocks |
| `LanguageServerOptionsExtensions.InitializeCustomProtocolRouting` (`:93`) | 240 lines (131 LOC), **CX 6** | A routing table written as code |
| `ReqnrollPackageDetector.GetReqnrollPackage` / `SpecFlowPackageDetector.GetSpecFlowPackage` | 44 LOC, CX 16 | Package detection has irreducible case analysis. Both are small, stable and tested |
| `RunTestOutcomeBridge.GetOrCreateProxyAsync` | 57 LOC, CX 20 | Essential defensive reflection (§4) |
| `StepDefinitionFileParser.AttributeStringInfo` | record | A data carrier, not logic |

The first two remain the clearest demonstration that **length without branching is not complexity**.

---

## 10. Candidate work

1. **Split `LspServerConnectionService`** (VS, 1,055 lines): the start and relaunch logic, lifecycle telemetry and the
   crash collector. Tracked in [#1533](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1533).
2. **Shared test data for the three crash-report parsers** (§4). Tracked in
   [#1534](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1534).
3. **A check that rejects new issue references in code comments** (§7), so the clean state holds. Not filed.
