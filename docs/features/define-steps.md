# Define Steps (F6)

**Status:** Implemented. Describes the system as it is; verify against the source files named in each section.
**Audience:** Maintainers working on the "Define missing steps" quick fix, step skeleton generation, or code actions on `.feature` files.

## 1. Purpose and scope

When one or more steps have no matching binding, a quick fix (lightbulb / Alt+Enter) offers to generate stub binding
methods in a new or existing step-definition file, with signatures and parameter types inferred from the step text.
Actions offered: "Define missing step", "Define step: …" and "Define all missing steps in file". Each of those groups
ends with a "Copy … to clipboard" action that puts the same method(s) on the IDE clipboard instead of editing a file
(`CopyStepDefinitionsHandler`). The same handler also
offers quick fixes for some parser errors (`ParserErrorActionBuilder`, with an `InsertKeywordTriggeredHandler`).

The edit is applied entirely client side. Telemetry distinguishes *offered* from *executed*.

## 2. Overview

```mermaid
flowchart LR
    IDE["IDE quick-fix UI"] -->|"textDocument/codeAction"| CAH["CodeActionHandler"]
    CAH --> BM["Binding match service<br/>(undefined steps)"]
    CAH --> DSAB["DefineStepsActionBuilder"]
    DSAB --> SS["StepScaffoldService<br/>(LSP.Core/Scaffolding)"]
    SS --> RANK["CandidateStepDefinitionFileRanker<br/>StepDefinitionTargetResolver"]
    SS --> REND["StepSkeletonRenderer<br/>StepDefinitionFileBuilder"]
    CAH -->|"CodeAction[] with WorkspaceEdit + Command"| IDE
    IDE -->|"applies edit, then executeCommand"| DST["DefineStepsTriggeredHandler"]
```

## 3. Flows

```mermaid
sequenceDiagram
    actor U as User
    participant IDE as IDE editor + LSP client
    participant G as IDE glue
    participant H as CodeActionHandler
    participant S as StepScaffoldService
    participant D as DefineStepsTriggeredHandler
    participant T as TextDocumentSyncHandler
    participant C as ICSharpBindingDiscoveryService

    U->>IDE: lightbulb on an undefined step
    IDE->>H: textDocument/codeAction (range, diagnostics)
    H->>S: build skeletons for undefined steps
    S-->>H: snippets rendered into create-file or append edits
    H-->>IDE: CodeAction[] (WorkspaceEdit + reqnroll.defineStepsTriggered [fileUri])
    H-)G: telemetry "CodeAction.DefineSteps.Offered"
    U->>IDE: picks an action
    IDE->>IDE: apply WorkspaceEdit (create or append to binding .cs)
    IDE->>D: workspace/executeCommand reqnroll.defineStepsTriggered
    D-)G: telemetry "CodeAction.DefineSteps.Executed"
    opt VS Code
        D->>IDE: window/showDocument (reveal the file)
    end
    IDE->>T: didOpen / didChange (.cs buffer)
    T->>C: parse, patch the registry
    Note over T,C: the step now matches
```

## 4. Glossary

| Term | Meaning here |
|---|---|
| **Skeleton** | The generated binding method (attribute, signature, body) for one undefined step. |
| **Snippet style** | The expression style of generated bindings: Cucumber expression or regex, sync or async. Set in `reqnroll.json`. |
| **Target file** | The step-definition file chosen to receive new methods (existing and ranked, or a new file). |
| **Offered / executed** | Telemetry for showing the action versus the client running its command after applying the edit. |

## 5. Key classes

| Class | Location | Responsibility |
|---|---|---|
| `CodeActionHandler`, `DefineStepsActionBuilder`, `ParserErrorActionBuilder` | `src/LSP/…LSP.Server/Features/CodeActions` | Builds the available actions at a range. |
| `StepDefinitionTargetResolver`, `CandidateStepDefinitionFileRanker` | `…LSP.Server/Features/CodeActions`, `…LSP.Core/Scaffolding` | Chooses which file receives the methods. |
| `IStepScaffoldService`, `StepScaffoldService`, `StepSkeletonDescriptor`, `StepSkeletonRenderer`, `StepDefinitionFileBuilder` | `…LSP.Core/Scaffolding` | Infers parameters and renders skeletons and files. |
| `DefineStepsTriggeredHandler` | `…LSP.Server/Features/CodeActions` | Handles `reqnroll.defineStepsTriggered`; emits the exact "executed" signal; reveals the file in VS Code. |
| `CopyStepDefinitionsHandler` | `…LSP.Server/Features/CodeActions` | Handles `reqnroll.copyStepDefinitions`; emits `CodeAction.CopyStepDefinitions.Executed`; sends `reqnroll/copyToClipboard` back to the client. |
| `CopyToClipboardInterceptor` / `serverClipboard.ts` / `ServerClipboard` | VS / VS Code / Rider client | Writes the text of `reqnroll/copyToClipboard` to the IDE clipboard. |
| `ScaffoldTrackingInterceptor` | `src/VisualStudio/…Extension/LspInterception` | Visual Studio only: registers a newly created `.cs` with the membership index before binding discovery runs. |

## 6. Behaviour and contracts

- **Client-side application.** The `WorkspaceEdit` is applied by the client; there is no `workspace/applyEdit` or
  `codeAction/resolve` round trip. When the edit creates or changes a `.cs` file, the resulting `didOpen`/`didChange`
  keeps the registry current.
- **Executed signal.** Each action carries `reqnroll.defineStepsTriggered` with the file URI; the client sends it after
  applying the edit. It is the server's only exact signal that the fix was chosen, and is not sent for a hand-written
  definition.
- **Copy to clipboard.** The copy action carries no edit, only `reqnroll.copyStepDefinitions` with the rendered
  method(s) as its argument: the methods only, separated by a blank line and indented as class members, with no class or
  `using`s. LSP has no clipboard API and the server may not run where the clipboard is, so the server relays the text
  back in a `reqnroll/copyToClipboard` notification and each client writes its own clipboard. The argument comes back
  from the client, so only a non-empty string is relayed. The copy action is never `IsPreferred`.
- **Order in Visual Studio.** The server lists the actions in the order it wants: preferred first, copy last. VS Code
  keeps that order. Visual Studio's LSP client ignores both the order and `IsPreferred`, sorting by its own
  `_vs_priority` field and then by title, so for Visual Studio (`IdeBehaviours.SortsCodeActionsByPriorityThenTitle`)
  `CodeActionHandler` sends each preferred action as a `VsPrioritizedCodeAction` with `Normal` and each copy action
  with `Low`. Other actions carry no priority and are sorted by title between them.
- **Reveal the file.** For clients with `HonorsShowDocumentRequests` the server uses `window/showDocument`. Clients that do
  not run `vscode.open` locally would forward it to the server, where it has no handler, so a code action must not carry
  only that command.
- **Telemetry.** `CodeAction.DefineSteps.Offered` (each time the action is offered, not a count of lightbulb opens, since
  Visual Studio and Rider may request code actions on every caret move; copy actions are not counted),
  `CodeAction.DefineSteps.Executed` and `CodeAction.CopyStepDefinitions.Executed` (no properties).
  See [../Telemetry-Events-Inventory.md](../Telemetry-Events-Inventory.md).
- **Step arguments.** Reqnroll passes a step's data table or doc string to the binding as an extra last argument, so
  the generated method ends with `DataTable dataTable` or `string multilineText` (the names Reqnroll's own snippets
  use), after any parameters inferred from the step text. The deduplication key includes the parameter types: the same
  step text with and without a table yields two same-named overloads, since one method cannot take both argument counts.
- **Expression escaping.** Generated bindings escape special characters for the chosen style and for the C# string
  literal; async style files import `System.Threading.Tasks` when the project has implicit usings disabled.

## 7. Pitfalls and design decisions

1. **Visual Studio needs the membership hint.** A new `.cs` file the quick fix creates is not yet in any project's index; without
   `ScaffoldTrackingInterceptor` injecting a `projectFiles` delta before the `didOpen` is forwarded, the file would be
   treated as unowned and contribute no bindings.
2. **No `codeAction/resolve`.** Computing the edit up front keeps one round trip and makes the action atomic.
3. **Code actions on `.cs` files are deferred.** IDEs merge actions from several servers, so a future "generate step from
   binding template" would appear beside the C# server's own without conflict.

## 8. Known limitations

- "Offered" is observable; "accepted" is observable only through the executed command.

## 9. Testing

| Layer | Where |
|---|---|
| Scaffolding services | `tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests/Scaffolding` |
| Action builders, triggered handler | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Features/CodeActions` |
| End to end | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs/Features/Editor/DefineSteps.feature`, `DefineStepsTriggered.feature` |
