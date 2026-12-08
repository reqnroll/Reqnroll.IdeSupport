# Step Rename (F16)

**Status:** Implemented. Describes the system as it is; verify against the source files named in each section.
**Audience:** Maintainers working on renaming steps across `.feature` and C# files, rename validation, or rename edit delivery per client.

## 1. Purpose and scope

Renaming a step text, from either a `.feature` step line or a C# `[Given("...")]` attribute string, updates every occurrence
across the workspace: the attribute string in the binding class and every matching step in every `.feature` file. Behaviour:

- **Parameter preservation.** Parameter slots (`(.*)`, `(\d+)`, Cucumber `{param}`) are preserved; only the non-parameter text
  is renamed. Parameter count and expression types must be identical before and after.
- **Scenario Outline blocking.** Steps whose feature text contains `<placeholder>` tokens are not renamed; doing so would
  corrupt the outline's data binding.
- **Derived attributes.** A custom attribute deriving from `[Given]` and friends is supported: the string literal changes and
  the attribute type name is kept.
- **Unambiguous cursor.** In C# the cursor must be inside the target attribute's string literal. On a method with several
  binding attributes, a cursor on the signature or between attributes makes `prepareRename` return null, so the standard rename
  gesture is unavailable and the user uses the Reqnroll rename command, which shows a picker.
- **Scoped duplicates.** Several methods may share one expression with different `[Scope]`s; each is its own picker target,
  disambiguated by a scope suffix such as "Given text [@tag1]".
- **Linked bindings.** A binding linked into several projects renames matching steps in all including projects.

## 2. Overview

```mermaid
flowchart LR
    CLIENT["IDE client<br/>F2 / Shift+F6 / Reqnroll rename command"] -->|"prepareRename, rename"| RH["RenameHandler"]
    CLIENT -->|"reqnroll/renameTargets, selectRenameTarget"| RTH["RenameTargetsHandler"]
    RH --> BR["RenameBindingResolver"]
    RH --> VAL["StepRenameValidator<br/>(LSP.Core/Rename)"]
    RH --> NNR["NewNameReconciler"]
    RH --> LIT["CSharpAttributeLiteralResolver<br/>(syntax-tree cache)"]
    RH --> WEB["WorkspaceEditBuilder"]
    RTH --> BR
    RTH --> SES["RenameSessionManager<br/>(30 s pending target)"]
    WEB -->|"annotated DocumentChanges or legacy Changes"| CLIENT
    RH --> PAC["RenamePostApplyCoordinator<br/>(push edit for VS; re-derive closed-file match sets)"]
```

## 3. Flows

### 3.1 Single-binding rename

```mermaid
sequenceDiagram
    actor U as User
    participant IDE
    participant R as RenameHandler
    participant V as StepRenameValidator
    participant S as StepDefinitionFileParser / literal resolver
    participant W as WorkspaceEditBuilder

    U->>IDE: F2 on step text or attribute string
    IDE->>R: textDocument/prepareRename (uri, position)
    alt non-binding or multi-attribute position
        R-->>IDE: null (rename unavailable)
    else one binding
        R-->>IDE: range of renameable text
        U->>IDE: new expression
        IDE->>R: textDocument/rename (uri, position, newName)
        R->>V: ValidateNewName (rules 3 to 6)
        alt invalid
            R-->>IDE: ResponseError -32803 (edit rejected) with message, shown in a dialog
        else valid
            R->>S: attribute span + literal kind (from buffer or disk)
            R->>W: 1 C# edit + N feature edits
            W-->>R: WorkspaceEdit (negotiated shape)
            R-->>IDE: WorkspaceEdit
            opt some files unreachable
                R-->>IDE: window/showMessage warning
            end
        end
    end
```

### 3.2 Multi-attribute rename (custom command and picker)

```mermaid
sequenceDiagram
    actor U as User
    participant IDE
    participant T as RenameTargetsHandler
    participant R as RenameHandler

    U->>IDE: Reqnroll "Rename Step" on a multi-attribute method
    IDE->>T: reqnroll/renameTargets (uri, position)
    T-->>IDE: targets (label, expression, attributeIndex, range) per binding attribute
    alt one target
        IDE-->>U: go straight to rename
    else several
        IDE->>U: picker
    end
    IDE-)R: reqnroll/selectRenameTarget {uri, version, attributeIndex, position} (notification)
    Note over R: pending session for the chosen binding, 30 s
    U->>IDE: new expression
    IDE->>R: textDocument/rename (uri, position, newName)
    Note over R: position plus pending session identify the binding, the attribute span is re-parsed
    R-->>IDE: WorkspaceEdit
```

### 3.3 Applying the edit

Both flows above end with the edit built. The server's caches (binding registry, match sets of closed feature files)
are updated only once the client says it applied the edit, so the server stages the updates before it answers and
commits or drops them later. Visual Studio applies the edit only from a `workspace/applyEdit` push, which the server
sends after the response; the other clients apply the edit returned in the response and report back.

```mermaid
sequenceDiagram
    actor U as User
    participant IDE
    participant SC as SourceControlEditCheckInterceptor (VS only)
    participant R as RenameHandler
    participant C as RenamePostApplyCoordinator

    IDE->>R: textDocument/rename (uri, position, newName)
    R->>C: StagePendingCommit (cache updates the edit implies)
    alt Visual Studio (AppliesRenameResponseEditNatively)
        R-->>IDE: empty WorkspaceEdit
        IDE-->>U: status bar "Step renamed successfully"
        Note over R,C: response sent first, then the push runs on its own
        C->>SC: workspace/applyEdit (the real edit)
        opt it changes read-only files
            SC->>U: source control prompt (QueryEditFiles, all files at once)
        end
        alt editing allowed
            SC->>IDE: workspace/applyEdit
            IDE-->>C: applied: true, or applied: false (failureReason)
        else editing refused or cancelled
            SC-->>C: applied: false ("X is read-only and was not made writable")
        end
        alt applied
            C->>C: commit staged cache updates
        else not applied, or push failed
            C->>C: drop staged cache updates
            C->>IDE: reqnroll/renameNotApplied (uri, message)
            IDE-->>U: dialog "The step was not renamed: ..."
        end
    else VS Code, Rider
        R-->>IDE: WorkspaceEdit
        IDE->>IDE: apply the edit
        alt applied
            IDE->>R: reqnroll/renameApplied (applied: true)
            R->>C: commit staged cache updates
        else not applied
            IDE-->>U: error from the client
            IDE->>R: reqnroll/renameApplied (applied: false)
            R->>C: drop staged cache updates
        end
    end
```

The push does not happen inside the request: `textDocument/rename` runs on OmniSharp's serial lane, and a client
round-trip there, including Visual Studio opening closed files, would hold up every edit and request behind it. So a
failed push has no request left to fail, which is why it is reported with its own notification.

Source control is asked before Visual Studio sees the push because Visual Studio's own answer cannot be trusted for this
case. Left to itself, its editor asks while applying the edit, one file at a time; if the user cancels, that file's change
is dropped but files already changed stay changed, and its LSP client still answers `applied: true` (it does not check
whether a buffer edit was cancelled). The `.feature` steps would be renamed and the step definition not, with the server
committing the rename.

## 4. Glossary

| Term | Meaning here |
|---|---|
| **Rename target** | One binding attribute that can be renamed, with a label and the attribute's range. |
| **Pending session** | The target chosen in the picker, accepted for the next `rename` for 30 seconds, keyed by `(uri, version)`. |
| **Change annotation** | LSP 3.16 metadata grouping and labelling edits for a confirmation preview. |
| **`NeedsConfirmation`** | Annotation flag asking the client to confirm before applying. |
| **Literal kind** | Regular `"..."` versus verbatim/raw string, which determines escaping. |
| **Applies natively** | `AppliesRenameResponseEditNatively`: the client applies whatever the rename response carries. |

## 5. Key classes

| Class | Location | Responsibility |
|---|---|---|
| `RenameHandler` | `src/LSP/…LSP.Server/Features/Rename` | `prepareRename` and `rename`; validation, edit assembly, partial-failure messages. |
| `RenameTargetsHandler`, `RenameTargetsParams/Response`, `SelectRenameTargetParams` | same | Candidate enumeration and the pending-session selection. |
| `RenameBindingResolver`, `RenameBindingIdentity`, `NewNameReconciler`, `CSharpAttributeLiteralResolver` | same | Cursor → candidate bindings; reconcile new name with the existing shape; locate the C# literal (shared syntax-tree cache). |
| `WorkspaceEditBuilder`, `RenameChangeAnnotations`, `ChangeAnnotationIdentifierKeySerialization` | same, `…LSP.Core/Rename` | Negotiated edit shape and annotation ids (`reqnroll.rename.feature`, `reqnroll.rename.binding`). |
| `RenamePostApplyCoordinator` | same | Visual Studio push, and re-deriving the match sets of closed feature files from their post-rename text. |
| `StepRenameValidator`, `RenameSessionManager`, `FeatureStepTextBuilder`, `StepExpressionParameters` | `…LSP.Core/Rename` | Validation rules, sessions, feature text building. |
| `RenameStepCommand`, `RenameStepService`, `RenameStepState` | `src/VisualStudio/…Extension/RenameStep` | Visual Studio command. |
| `renameStep.ts` | `src/VSCode/src/commands` | VS Code command with targets, picker and selection. |
| `RenameFeatureStepAction`, `RenameCSharpStepAction`, `FeatureStepRenameElementAction`, `RenameStepRunner`, `RenameWorkspaceEditApplier` | `src/Rider/…/actions` | Rider. |

## 6. Behaviour and contracts

**Validation rules** (in order; failure returns an error with a human-readable message):

| # | Rule | Message | Scope |
|---|---|---|---|
| 1 | Cursor must resolve to a single binding | "No step definition found at this position" | prepareRename + rename |
| 2 | Expression must be a plain string literal (not constant, concatenation or expression) | "Step definition expression cannot be detected" | prepareRename |
| 3 | Non-parameter parts must not contain operators of the binding's *own* syntax | "The non-parameter parts cannot contain expression operators" | rename |
| 4 | Parameter count must match | "Parameter count mismatch" | rename |
| 5 | Explicit parameter expressions must be compatible (same type and range) | "Parameter expression mismatch" | rename |
| 6 | Matching feature steps must not contain outline placeholders | "Could not rename step with placeholders in scenario outline: {step text}" | rename |
| 7 | Owning project needs a valid registry with membership populated | "The project is not initialized yet" / "No Reqnroll project with feature files found" | prepareRename |
| 8 | For linked bindings, every including project's feature files must be reachable | un-reachable files are logged and the user warned with `window/showMessage` | rename (post-edit) |
| 9 | The binding's source must be inside the solution: it has a source location, that location exists on this machine, and the file is owned by a registered project or lies under a workspace folder | "'{method}' is declared in a referenced assembly that has no source information…" / "…whose source ('{path}') is not on this machine…" / "…declared in '{path}', which is outside the solution…" | prepareRename (`.cs`; `.feature` only when no candidate passes) + rename |
| 10 | For a regex, every matching feature step must get plain step text for the new expression (see *Feature step text* below) | "Cannot rename: the new expression has regex syntax with no plain-text form for the step \"{step text}\" ({file}, line {n})." plus "{k} more steps have the same problem." | rename |

*Rule 9.* A binding discovered from a referenced assembly whose source is not part of the solution is unalterable.
Without the check, a readable file outside the solution was edited, and a missing or unresolved location produced only the
`.feature` edits, leaving every renamed step unbound. `RenameBindingResolver.GetUneditableReason` applies it before any edit
is built and the rejection uses the `-32803` edit-rejected contract, so all three clients show the reason. Unlike the other
`prepareRename` rules it throws rather than returning null, so the user learns why instead of getting no rename box.
For an ambiguous `.feature` step, `RenameBindingResolver.FindBindingsAtFeatureStep` leaves out the candidates that fail
the rule whenever at least one passes, so the `reqnroll/renameTargets` picker never offers them and plain F2's
first-candidate fallback never lands on them. Every path that lists or indexes those candidates goes through that one
method (the picker, `reqnroll/selectRenameTarget`'s index-to-binding lookup, the index-only fallback and `prepareRename`'s
placeholder), so a picked index always means the same binding. When no candidate passes, the list is kept whole and the
rename is refused with the reason: `renameTargets` never fails with it (Rider reports a failed `renameTargets` as "server
not running"), so in that case the VS command and Rider show the reason only after the new name is entered. A workspace
folder counts as well as project ownership because Rider registers only the projects in its runnable-projects model.

*Rule 3.* Cucumber expressions treat only `{ } ( ) \ /` as special, so `?`, `*`, `+`, `[...]`, `^`, `$`, `|` are plain literals
there (a currency amount like `${float}`), while in a regex the full operator set changes matching. `StepRenameValidator`
picks the forbidden set with `CucumberExpressionDetector.IsCucumberExpression` on the original expression (the same
classification discovery uses) and scans each non-parameter segment of the new expression. Escaped operators are excluded.
Parameter slots are found with a regex matching both capture groups and `{param}` placeholders.

**Feature step text.** `FeatureStepTextBuilder.Build` rewrites each `.feature` usage. It tries static-segment
substitution first, then the old regex's captured values, then Scenario Outline placeholders. For a regex expression the
static text is regex source, not step text: one leading `^` and one trailing unescaped `$` are trimmed, and escapes are
turned back into the characters they match (`StepExpressionParameters.ToStepText`). Static text with no single literal form
(a group, alternation, a character class, a quantified character, `\d`) is kept only when the rename left that segment
as it was; the step's own text between the matched groups is then reused. If no strategy applies, a Cucumber expression
is written as it is (its `{int}` is left in the step for the user to fill in), but for a regex `Build` returns null. The
handler then refuses the whole rename with the edit-rejected error, naming the first such step (text, file name, line)
and counting the others, so neither the step definition nor any `.feature` file is changed. Renaming the step definition
without those steps would leave them unbound. `prepareRename` cannot predict this: it has no new name yet, and whether a
step can be rebuilt depends on it. The reverse direction,
`DeriveExpressionFromEditedText`, used when a rename starts from a `.feature` step's own text, compares the regex's static
text as step text. It keeps the anchors and the source of every unedited segment, and escapes the edited text.

**C# attribute resolution.** At rename time the handler reads the `.cs` file (document buffer if open, else disk), parses it
through the shared syntax-tree cache, finds the method matching the registry's recorded location, walks its attributes to the
one whose expression matches, and extracts the literal's span, kind (regular versus verbatim/raw, deciding escaping) and raw
text. A raw literal (`"""..."""`) keeps its delimiters and indentation and its content is written unescaped; when the new
text cannot be written raw (a line break, a quote run as long as the delimiter, or a single-line literal starting or ending
with a quote) a regular literal with the same value is written instead. This is fast (single file, typically under 50 ms) and always reflects what the user sees, including unsaved edits.

**Edit shape.** `WorkspaceEditBuilder` reads the client's `workspace.workspaceEdit` capabilities once per rename and emits an
annotated `DocumentChanges` edit when the client advertises both `documentChanges` and `changeAnnotationSupport` (VS Code), else
the legacy `Changes` map (Visual Studio never advertises annotation support). The `feature` annotation sets
`NeedsConfirmation = featureFileCount > 1` unconditionally, with no opt-out; the `binding` annotation does not ask. Document
versions are always null (`OptionalVersionedTextDocumentIdentifier` without a version).

**Delivery per client.**

- **VS Code.** `renameStep.ts` queries `reqnroll/renameTargets`; for zero or one candidate it goes straight to the native
  rename; for several it shows a QuickPick and sends `reqnroll/selectRenameTarget`. `vscode-languageclient` applies the
  returned `WorkspaceEdit` natively.
- **Visual Studio.** `RenameStepCommand` (both editor context menus) queries targets, prompts for the new text, and sends
  `textDocument/rename`. Visual Studio's rename request goes through the owned pipe, which swallows the handler's return
  value, so the server sends the real edit with `workspace/applyEdit` (unannotated `DocumentChanges`) and returns an empty
  edit in the response (behaviour `AppliesRenameResponseEditNatively`). The pushed text is encoded when it contains `$0`,
  which Visual Studio would otherwise delete as a caret marker (behaviour `TreatsDollarZeroInEditTextAsCaretMarker`); the
  server's own copy of each document is updated from the plain text.
- **Rider.** No native rename bridge exists for LSP, so `RenameStepRunner` runs disambiguate → prompt → `textDocument/rename`
  and `RenameWorkspaceEditApplier` applies the returned edit locally inside one write command. In `.feature` editors the
  platform's own Rename (`RenameElement`: Refactor menu, context menu, Refactor This and every keymap's Rename shortcut)
  runs this flow too: `FeatureStepRenameElementAction` wraps the registered `RenameElement` after start-up, as Step Into is
  wrapped. Without it, Rider's Rename shows a rename box but its request names no picked binding, so nothing is renamed.
  The `.cs` side is context-menu only, leaving Rider's C# Rename alone.

**Post-apply.** `RenamePostApplyCoordinator` pushes the edit for Visual Studio only; only when its `ApplyWorkspaceEditResponse`
comes back `Applied = true` does cache work proceed. A reported failure, such as a locked file, or a push that fails
outright short-circuits before any cache is touched, and the server sends `reqnroll/renameNotApplied` with a message that
Visual Studio shows in the same dialog as a refused rename: the rename response has already gone, so it cannot carry the
failure. It first refreshes the registry for the edited `.cs` file, then bumps the content generation of each
touched `.feature` file that is **not open**, invalidates its match sets and re-derives them from the post-rename text,
which was computed when the rename was staged. Open files get this from the `didChange` their edit triggers, but a closed
file never does. A rewrite of closed files ends with one code lens refresh, since the registry refresh before it ran
before those usages were back in the cache. The rules are in
[../architecture/derived-state-versioning.md](../architecture/derived-state-versioning.md).

**Error handling.**

| Scenario | Behaviour |
|---|---|
| A file the edit changes is read-only or locked | The client cannot apply the edit. VS Code applies the edit as a whole and shows "Rename failed — the edit could not be applied". Rider checks every target is writable before writing and shows an error. In Visual Studio, `SourceControlEditCheckInterceptor` asks source control about the read-only files before the push reaches the editor (the user may be offered to check them out or make them writable); if editing is refused or cancelled, nothing changes, the server is answered `applied: false`, and it sends `reqnroll/renameNotApplied`, which Visual Studio shows in a dialog. Either way the server learns `applied: false` (from `reqnroll/renameApplied`, or from the push's answer) and drops the staged cache updates. |
| Membership pending (no `projectFiles` baseline) | Rename proceeds for resolvable files, then `window/showMessage` says the project's steps may not have been updated. |
| Linked project has not sent membership | Same as pending; logged and reported; user advised to reload the project. |
| Registry becomes `Invalid` between prepare and rename | `ResponseError("The binding registry has been invalidated. Please try again after the project finishes loading.")` |
| User edits the `.cs` between prepare and rename | The edit targets the current buffer, which is correct. |

## 7. Pitfalls and design decisions

1. **Parse at rename time; do not store spans in the registry.** Spans and literal kinds are needed only for an infrequent,
   user-invoked operation. Storing three fields per attribute would go stale on every `.cs` keystroke and complicate the
   registry. A dynamic parse is simple and always current.
2. **Visual Studio double-applies if the response carries the edit.** Its pipeline applies a returned edit as well as the pushed
   one; hence the empty response plus `applyEdit` push for the behaviour flag, and no push at all for other clients.
3. **Re-derive closed files explicitly, and only after success.** Invalidating a closed file before the open-file race
   dropped the rebuild entirely (inlay hints vanished for the whole file after a rename). Invalidating without re-deriving
   leaves the file out of Find Usages and the usage counts until the next full scan.
3a. **Derive the post-rename text from the staged edit, not from the disk at commit.** At commit the file may hold the text
   from before the rename or already the text after it, depending on how the client applies the edit, so reading it risks
   applying the edit twice.
4. **Return null from `prepareRename` for multi-attribute positions.** The standard gesture cannot express a mid-rename picker,
   so the custom request/selection pair is used instead.
5. **Operators depend on the binding's syntax.** One shared forbidden list would block legitimate Cucumber literals or allow
   regex operators.
6. **Annotated edits need negotiation.** Sending annotations to a client that does not advertise support is a protocol error;
   always read the capability per rename.
7. **Ask source control before Visual Studio applies the push, not during.** Visual Studio's LSP client applies the documents
   of a `workspace/applyEdit` one by one, ignores a buffer edit that was cancelled, and does not roll back the documents it
   already changed, so its `applied: true` does not prove the edit happened. Prompting from inside the edit also let other
   editor work fail with "Master edit already in progress". Asking first, for all read-only files together, makes a refusal
   change nothing.

## 8. Known limitations

- Whether Visual Studio applies the pushed multi-file edit as one undo transaction or several has not been verified live
  (open question O3 in the [register](../LSP-IDE-Support-Open-Questions.md#1-open-questions)).
- Visual Studio never sees the confirmation preview, because it never advertises change-annotation support.
- In Visual Studio, an edit cancelled for any reason other than a refused source control check (for example by another
  extension handling the buffer's changing event) is still answered `applied: true`, so the server commits a rename that
  only partly happened. Only files read-only on disk are checked before the push.
- `NeedsConfirmation` is set for any multi-`.feature`-file rename, not just cross-project ones, with no way to opt out.
- Document versions are always null; no client has rejected versionless edits so far.

## 9. Testing

| Layer | Where |
|---|---|
| Validator, session manager, feature text building | `tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests/Rename` |
| Handlers, builder, coordinator | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Features/Rename` |
| End to end | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs/Features/Editor/RenameSteps.feature` |
| Clients | `tests/VisualStudio/…Tests`, `src/VSCode/src/test`, `src/Rider/src/test` |
