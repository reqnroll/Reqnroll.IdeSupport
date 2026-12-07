# Binding Discovery

**Status:** Implemented. Describes the system as it is; verify against the source files named in each section.
**Audience:** Maintainers working on how step and hook bindings get into the registry: Roslyn source discovery, the reflection connector, scope handling, or discovery triggers and gating.

## 1. Purpose and scope

The server maintains, per project, a registry of step-definition and hook bindings: patterns, source locations,
parameter types and scopes. Nearly every step-related feature reads it. This document describes the two discovery
sources, how their results merge, when each runs, which projects they run for, and the rules that keep the two paths
equivalent. Which project owns a file is in [workspace-and-membership.md](workspace-and-membership.md); what happens
after the registry changes is in [server-pipeline.md](server-pipeline.md).

## 2. Overview

```mermaid
flowchart LR
    CS[".cs edit<br/>(didOpen / didChange)"] --> ROS["Roslyn discovery<br/>CSharpBindingDiscoveryService<br/>(in process)"]
    BUILD["Build detected<br/>(watched output assembly)"] --> CDS["ConnectorDiscoveryService"]
    CDS -->|"launch, args: assembly path"| CON["Binding Connector<br/>(out of process, per TFM)"]
    CON -->|"JSON on stdout"| CDS
    ROS -->|"patch one file"| PROV["ConnectorBindingRegistryProvider"]
    CDS -->|"replace whole registry"| PROV
    PROV --> REG["ProjectBindingRegistry"]
    PROV -->|"BindingRegistryChanged"| EVT["server pipeline"]
    NORM["ScopeNormalizer"] -.-> ROS
    NORM -.-> CON
```

| | Roslyn discovery | Reflection discovery (Connector) |
|---|---|---|
| Runs | In process, on every `.cs` edit | Out of process, after a build |
| Needs a build | No | Yes |
| Granularity | One file | Whole assembly |
| Strength | Immediate feedback | Authoritative: generated code, runtime-registered bindings, derived attributes |
| Weakness | Syntactic only | Not available until the next build |

## 3. Flows

```mermaid
sequenceDiagram
    participant C as IDE client
    participant S as TextDocumentSyncHandler
    participant R as CSharpBindingDiscoveryService
    participant W as ILspWorkspaceScopeManager
    participant P as ConnectorBindingRegistryProvider
    participant F as WatchedFilesHandler
    participant D as ConnectorDiscoveryService
    participant K as Connector process

    Note over C,P: A step-definition file is edited
    C->>S: didOpen / didChange (.cs)
    S->>R: discover bindings in that file
    R->>W: ResolveOwners(uri)  (index first, folder-prefix only before a baseline)
    loop each owning project
        R->>P: ApplyRoslynFileUpdateAsync (replace that file's bindings)
    end
    P-->>P: raise BindingRegistryChanged

    Note over C,P: A build completes
    C->>F: workspace/didChangeWatchedFiles (**/bin/**/*.dll)
    F->>D: refresh for the project whose output path matches
    D->>D: is this a Reqnroll test project?
    D->>K: run (assembly path)
    K-->>D: DiscoveryResult
    D->>P: replace the full registry (hash-match is a no-op)
    P-->>P: raise BindingRegistryChanged
```

An initial discovery run is also triggered on `reqnroll/projectLoaded`. Visual Studio does not rely on file watching
for builds: its client hooks `DTE.Events.BuildEvents.OnBuildDone` directly.

A change to a configuration file needs no build. `reqnroll.json` goes to the Connector, and its `bindingAssemblies`
decide which assemblies are searched. On a `workspace/didChangeWatchedFiles` event for a configuration file,
`WatchedFilesHandler` asks for discovery whether or not the IDE's own view of the configuration changed, and the
last-good hash decides whether the Connector runs. So a repeated notice, or a branch switched away from and back to,
costs nothing. The server does not watch files itself: VS Code and Rider act on its watcher registration, and the
Visual Studio extension [watches the files itself](client-visualstudio.md).

## 4. Glossary

| Term | Meaning here |
|---|---|
| **Binding** | A method with a Reqnroll step or hook attribute. One `ProjectBinding` per attribute. |
| **Registry** | `ProjectBindingRegistry`: the project's bindings. `Invalid` until the first discovery completes. |
| **Roslyn patch** | A per-file replacement of bindings layered on the current registry. |
| **Connector** | `Reqnroll.IdeSupport.LSP.Connector`: the out-of-process reflection scanner. |
| **Discovery result** | `DiscoveryResult` (`Reqnroll.IdeSupport.LSP.Connector.Models`): the Connector's JSON output. |
| **Last-good hash** | The hash of what the registry was last built from: the output assembly (path and last-write time) and the content of the project's `reqnroll.json`. A rebuild or an edit of that file changes it. |
| **Scope** | A binding's `[Scope]` restriction (tag, feature title, scenario title). |
| **Alternatives scope** | `BindingScope.Alternatives`: several scopes OR-ed. |
| **Test project** | A Reqnroll project that owns at least one feature file, as opposed to a bindings library. |

## 5. Key classes

| Class | Location | Responsibility |
|---|---|---|
| `CSharpBindingDiscoveryService` | `src/LSP/…LSP.Server/Discovery/Roslyn` | Routes a `.cs` edit to every owning project and applies the Roslyn patch. |
| `StepDefinitionFileParser` | `src/LSP/…LSP.Core/Parsing/CSharp` | Syntactic parse of a `.cs` file into step and hook bindings with scopes, plus structural validation. |
| `ConnectorBindingRegistryProvider` | `…LSP.Server/Discovery/Connector` | Owns the project's registry; applies patches and refreshes; raises `BindingRegistryChanged`. |
| `ConnectorDiscoveryService`, `IConnectorDiscoveryService` | same | Decides whether to run the Connector; runs it; handles failure. |
| `OutProcReqnrollConnector`, `OutProcReqnrollConnectorFactory` | `…/Discovery/Connector/AssemblyReflection` | Launches the Connector executable (`ProcessHelper.RunProcess`) and parses stdout. |
| `ReqnrollProjectDetector` | `…LSP.Core/Discovery` | The "is this a Reqnroll test project" gate. |
| `ScopeNormalizer` | `…LSP.Core/Bindings` | Single place that reduces a binding's scopes. |
| `BindingImporter` | `…LSP.Core/Bindings` | Imports wire entries; `GroupByAttribute`, `GetBindingError`. |
| `WatchedFilesHandler` | `…LSP.Server/Workspace` | Watches the configuration files, `**/.editorconfig`, `**/bin/**/*.dll` and `**/*.cs` (creation and change). |

## 6. Behaviour and contracts

### 6.1 Merge strategy

A Roslyn patch replaces the bindings from that one file in the owning registries. It is layered on the connector's
current registry and deliberately does not advance the last-good hash. A real build changes the hash, so the Connector
result then replaces the entire registry; with no rebuild the connector run is a hash-match no-op and the source-level
patch persists. The editor therefore reflects source edits immediately and still captures anything visible only after
compilation. A step renders as unbound only once the owning project has a valid registry; against an `Invalid`
registry, step matching is skipped and steps stay unclassified.

### 6.2 Index-driven routing

`CSharpBindingDiscoveryService` routes through `ResolveOwners`, which returns the set of owning projects from the
membership index, falling back to longest folder-prefix only for a project with no baseline yet. The patch fans out to
every owner (a linked `.cs` belongs to several). The same lookup gates it: a `.cs` that no project's index claims, for
example one excluded from its `.csproj` but open in the editor, contributes to no registry.

A `reqnroll/projectFiles` delta is a second source-level trigger. The binding files it adds are discovered, from the
open buffer when there is one and from disk otherwise, and the files it removes are purged. Both reach the projects that
consume a binding library's files without owning them (`BindingSourceConsumers`). A new file has no bindings in any
registry yet, so the library's consumers are recognised by the other files their registries report: files only that
library owns, or files the same delta removed.

A `workspace/didChangeWatchedFiles` event for a `.cs` file that was created or changed is the third. It is what a
branch switch or a pull produces for the files that are not open. `WatchedFilesHandler` hands all the files of one
notification to `CSharpBindingDiscoveryService.RefreshClosedFilesAsync` in the background, which:

- skips open files (the editor buffer is authoritative), files no project owns, files below an owning project's `bin`
  or `obj` folder and the generated `*.feature.cs` files, so a build costs little although it writes many `.cs` files;
- reads the rest from disk into the owning registries and those of the consuming projects, found the same way as for an
  added file;
- announces each project once, as a source-level patch, if any of the files had or now has bindings in it. A binding
  that only moved counts, because navigation uses the location.

A file reported as deleted that is on disk again is handled as a changed one: removing its bindings first would forget
who consumes them. A file that is gone is purged as before.

### 6.3 Which projects the Connector runs for

No client filters what it sends: Visual Studio and VS Code report every project, Rider every runnable project. The
server gates in `ConnectorDiscoveryService`, using `ReqnrollProjectDetector`:

| Signal | Effect |
|---|---|
| `ide.reqnroll.isReqnrollProject` in `reqnroll.json` | Authoritative both ways when present; absent falls through. Editing the file reloads config and re-triggers discovery. |
| A package reference whose name contains `Reqnroll` | The project uses Reqnroll. Covers every test-framework, tooling and extension package without an exact-name list. |
| `Reqnroll.dll` next to the output assembly | The project uses Reqnroll. Required for Rider (which sends no package references); covers transitive references and Visual Studio's transient empty list. |
| Owns at least one feature file, per the membership index | Only then is it a *test* project. A binding library's bindings reach the IDE through the referencing test project's output. |

The feature-file signal reads the membership index, never the folder, so a linked feature file counts. It reports
"unknown" until the baseline arrives, and unknown runs discovery. Legacy SpecFlow is deliberately not detected.

### 6.4 Failure and degradation

If the Connector fails (assembly locked by a test runner, corrupt binary) the server logs, retains the most recent valid
registry (Roslyn-derived bindings remain), warns with `window/showMessage`, and never clears the registry. It
operates degraded until the next successful run.

### 6.5 Connector process

Ported from the legacy `Reqnroll.VisualStudio` connector. The server launches the executable per request with the
assembly path as an argument and reads the JSON discovery result from stdout and the exit code; there is no
persistent pipe or port. It ships one .NET Framework build (net462) that uses `AppDomain` isolation,
because the cross-platform server cannot load a .NET Framework assembly into an `AssemblyLoadContext`. The server
picks the .NET Framework or the .NET build by the target project's TFM. The Connector's own log file is buffered and written only on a
discovery error or at `Info`/`Verbose` level.

### 6.6 Error parity

`ProjectBinding.Error` is the single field every diagnostics consumer reads (C# binding squiggles, `.feature`
near-miss enrichment), so both paths must populate it identically for the same failure. The connector path combines a
binding-level import error with the scope's error. The Roslyn path (`CombineErrors`) folds in the same scope error plus
a malformed step expression's exception (from the real `Cucumber.CucumberExpressions` and `Cucumber.TagExpressions`
libraries) alongside the structural-validation error: binding type must be a class and not generic; a method on an
abstract type must be static; a method must not be `async void`; the four non-scenario-scoped hook types must be
static.

### 6.7 Scope parity

A binding's `[Scope]`s decide which scenarios it applies to, and both paths must give the same answer for the same
source, since Roslyn results replace a file's Connector results on every edit and any difference would look like a change
nobody made. Reqnroll's runtime registers **one binding per scope** over the union of class-level `[Scope]`s,
method-level `[Scope]`s and, for a hook, each tag on the hook attribute. Those are **alternatives (OR)**. Inside one
scope, `Tag`, `Feature` and `Scenario` must **all** match (AND). The Connector sees the runtime registry (one wire entry
per scope); Roslyn rebuilds the same union from syntax.

```mermaid
flowchart LR
    SRC["C# source<br/>[Scope] on class and method, hook tags"]
    RT["Reqnroll runtime registry<br/>one entry per scope"]
    CON["Connector import<br/>BindingImporter.GroupByAttribute"]
    ROS["StepDefinitionFileParser<br/>class + method + hook-tag scopes unioned"]
    NRM["ScopeNormalizer"]
    BIN["One binding per attribute<br/>Scope = null, one scope, or Alternatives"]
    USE["Step matching, usage counts, hook match-count lens,<br/>go to matching scenarios, rename"]
    SRC --> RT --> CON --> NRM
    SRC --> ROS --> NRM
    NRM --> BIN --> USE
```

`ScopeNormalizer` uses only rewrites that cannot change which scenarios match:

| Rule | Why it is exact |
|---|---|
| No scope, or a scope that restricts nothing (bare `[Scope]`), makes the binding unrestricted (`Scope == null`). | `X OR everything = everything`. The hook lens then shows "all scenarios". |
| Scopes with the same feature and scenario title merge, OR-ing their tags (`@a` + `@b` becomes `(@a) or (@b)`); each member is parenthesized so a full tag expression stays a self-contained group. | `(t1 AND F) OR (t2 AND F) = (t1 OR t2) AND F` |
| A scope with that title and no tag absorbs the tagged ones. | `F OR (t AND F) = F` |
| Duplicates collapse, bare tag names get `@`, groups and tags sort ordinally. | Attribute order is not promised by reflection, so the result must not depend on it. |
| A scope that arrived with an error is never merged or absorbed. | Its error must stay visible. |

Examples:

| Source | Runtime entries | Resulting `Scope` |
|---|---|---|
| `[Scope(Tag="@a")] [Scope(Tag="@b")]` | `@a`, `@b` | one scope, tag `(@a) or (@b)` |
| `[Scope(Tag="@web")] [Scope(Feature="Checkout")]` | `@web`, `Feature=Checkout` | alternatives |
| class `[Scope(Tag="@ui")]`, method `[Scope(Feature="Checkout")]` | `@ui`, `Feature=Checkout` | alternatives (class and method are OR-ed, not AND-ed) |
| `[Scope(Feature="Checkout")] [BeforeScenario("web","smoke")]` | `Feature=Checkout`, `@web`, `@smoke` | alternatives |
| `[Scope] [Scope(Tag="@web")]` | one unrestricted, `@web` | `null` |
| `[Scope(Tag="@web", Feature="Checkout")]` | one entry | one scope, both required |

### 6.8 Method identity

The Connector attaches a `MethodIdentity` to every step definition and hook it can describe: the declaring assembly's
display name and the method's documentation-comment ID (`M:MyApp.Steps.Add(System.Int32,System.Int32)`), in the forms
Roslyn reads natively (`AssemblyIdentity.TryParseDisplayName`, `DocumentationCommentId.GetSymbolsForDeclarationId`).
The wire `Method` (`Steps.Add(Int32)`) carries only the short declaring-type name, so it cannot tell same-named classes
in different namespaces apart; the identity can.

- **Where it comes from.** `DocumentationCommentIdBuilder` builds the ID from dnlib metadata, located by the binding's
  metadata token. It loads no types, so the .NET and .NET Framework connectors behave the same and a missing parameter
  type's assembly cannot make it throw. The token is cross-checked against the reported declaring type.
- **What has none.** Methods Reqnroll never binds: generic methods, methods of generic types, special-name methods, and
  parameter types with no ID form (function pointers, generic parameters). Closed generic parameter types
  (`List<Book>`, `int?`) do get one, since step argument transformations produce them. Bindings in an assembly with no
  file behind it (loaded from bytes, emitted at run time, inside a single-file bundle) have none either, since dnlib reads
  the file; computing the identity by reflection inside the test assembly's load context would cover them, but they are
  deliberately out of scope. The supported external shapes, a DLL referenced by path and a NuGet package, are both
  loaded from files.
- **Never a reason to fail.** Any error computing an identity leaves that binding without one; discovery goes on.
  Older connectors and the Roslyn path send none, and `BindingImporter` treats a malformed identity as absent.
- **Consumers.** `BindingImporter` shares a `ProjectBindingImplementation` between the bindings of one method by
  identity when present (by the wire `Method` otherwise), and `GroupByAttribute` keeps identified methods apart. The
  implementation exposes it as `ProjectBindingImplementation.Identity`.
- **Source backfill.** `ConnectorDiscoveryService` re-parses each binding's source file to anchor it on its method
  declaration and attribute. `MethodIdentityMatcher` narrows the methods with the binding's name to the one the
  identity describes (namespace-qualified declaring type, then parameter count, then parameter types by normalized
  simple name), so overloads and same-named methods of other classes in the file are no longer anchored on the first
  declaration. A narrowing step that would leave nothing is skipped, since the source may have changed since the build.
- **Rename.** `RenameBindingIdentity` names the method by its identity, so a disambiguation between same-named methods
  in different namespaces finds the picked binding again.

### 6.9 Non-literal attribute arguments

Roslyn discovery reads attribute arguments from syntax, so it evaluates only string literals (regular, verbatim, raw),
`int` literals for a hook `Order` (optionally signed), and hook tags written out in place as separate arguments or as an
array. `StepDefinitionFileParser.ReadString` is tri-state: **absent** (not given, or the `null` literal), **resolved**,
or **unresolved** (a `const`, `nameof(...)`, a concatenation, an interpolated string). An unresolved argument is
recorded in `ProjectBinding.Unresolved`, never treated as absent:

| Argument | Unresolved effect |
|---|---|
| Step expression | No regex at all (never the method-name regex). The binding is invalid and matches nothing. |
| `[Scope]` `Tag` / `Feature` / `Scenario` | The binding is invalid; dropping the value would widen the scope. |
| Hook tag | The hook is invalid; dropping it would make a tagged hook look untagged. |
| Hook `Order` | The hook stays valid and sorts with the default order. |

An unresolved binding carries no `Error`: nothing is wrong with the user's code, and the near-miss lookup only reads
`Error`. The "undefined step" diagnostic is therefore **not** suppressed for steps such a binding might match. A
genuinely undefined step stays visible; a step bound through a constant shows as undefined until the first build.

**Carry-over.** `ProjectBindingRegistry.ReplaceBindings` passes the freshly parsed bindings through
`UnresolvedArgumentCarryOver`, which fills each unresolved argument from the binding it replaces, keeping the fresh
locations and line numbers. A parsed binding is paired with a replaced one of the same method identity (as in the
supersede check) and step type or hook type. A known expression claims the replaced binding with the same expression;
unknown ones take the rest, one with one, or several in attribute-line order when every leftover has a distinct line.
Hooks pair one with one only. A value is taken only when the replaced binding is valid and its value for that argument
came from the compiled assembly (`ProjectBinding.CompiledValues`: all arguments for a Connector binding, none for a
parsed one, the carried ones after a carry-over). So a literal the user has just replaced with a constant is never
kept as that constant's value. If the constant itself is edited, the carried value is stale until the next build.

The carried value is the last *successful* build's. A build that fails produces no new assembly (a failed rebuild
removes it, and the Connector logs "Output assembly not found"; a failed incremental build leaves the old one,
whose hash still matches), so the registry keeps the last Connector run, and every reconciliation carries its values
again. A constant that has been deleted therefore keeps its binding valid until a build succeeds. This is accepted:
detecting it would mean resolving constants from source, which Roslyn discovery deliberately does not attempt.

## 7. Pitfalls and design decisions

1. **One binding per attribute is a contract.** The CodeLens handlers, `FindMatchingScenariosHandler` and the rename
   picker identify a binding by its attribute's location and keep the first found. With one binding per scope, a hook
   with two scopes would be counted against its first scope only and the rename picker would list the attribute twice.
   `BindingImporter.GroupByAttribute` groups wire entries identical but for scope. The wire carries no attribute ordinal,
   so two textually identical attributes on one method form one group; they already share one `BindingId`, which
   excludes scope. `ScopeParityTests` pins parity across scenario tag combinations in either entry order.
2. **Roslyn runs in process, deliberately.** Its value is immediacy; out of process it would serialize the full
   payload over IPC on every edit event. Only the expensive reflection scan is out of process. The cost is a Roslyn
   dependency in `LSP.Core`, accepted as stable.
3. **stdin/stdout, not a pipe or port.** Simplest, no collisions, inherently local and restricted to the launching
   process, so there is no network-exposed channel to secure. The Connector is launched per request, not kept running.
4. **Skipping a real test project is worse than one redundant run.** Hence "unknown runs discovery".
5. **A shared project is never discovered.** It produces no assembly; its bindings reach the registry through each
   importing project. See [workspace-and-membership.md](workspace-and-membership.md).
6. **Never advance the last-good hash from a Roslyn patch.** Doing so would make the next real build look like a no-op
   and leave a source-derived registry in place.

## 8. Known limitations

- **Custom-derived binding attributes are not found by Roslyn discovery.** The parser is syntactic only (a single file,
  no compilation) and recognizes bindings by simple attribute name. A user attribute deriving from a Reqnroll one
  (`class GivenWebAttribute : GivenAttribute`) is found only by the Connector after a build, so its steps appear
  unmatched until then. Closing it needs a project `Compilation` and base-type walking, which is a larger change to how
  files are obtained. A skipped test in `StepDefinitionFileParserTests` records it.
- The runtime compares feature and scenario titles case-insensitively (`BindingScope.Match`), while
  `ProjectBinding.MatchScope` compares case-sensitively. This predates scope normalization and is independent of it.
- **A consumer of a binding library is only known by bindings it already has.** When a delta adds a file to a library,
  or a file of it changes, and the consumer's registry reports nothing else from it (for example its first
  step-definition file), the consumer learns of the new bindings at its next build.
- **A re-read from source replaces what the Connector found in that file**, so the custom-derived attributes above are
  lost for a file that changed on disk until the next build.
- **A file opened between its change on disk and the client's report of it** is left to its buffer, and opening a file
  the Connector already covered does not parse it. Its bindings are updated at the first edit or the next build.

## 9. Testing

| Layer | Where |
|---|---|
| Parser, scope normalizer, importer, scope parity (`ScopeParityTests`) | `tests/LSP/Reqnroll.IdeSupport.LSP.Core.Tests/Bindings`, plus `…LSP.Connector.Tests` |
| Discovery service, routing, gating, provider | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Tests/Discovery` |
| Roslyn and reflection end to end through a simulated client | `tests/LSP/Reqnroll.IdeSupport.LSP.Server.Specs/Features/Discovery`, using `…Specs.BindingsFixture` |
| Connector for each kind of target framework (net481, net8.0, net10.0), and a multi-targeted project announced with one framework and then another | `…Specs/Features/Discovery/TargetFrameworkDiscovery.feature`, using the fixture's build for each framework |
| External binding assemblies (DLL by path, NuGet package) | `…Specs/Features/Navigation/ExternalBindingNavigation.feature`, using `…Specs.ExternalBindingsFixture` |
