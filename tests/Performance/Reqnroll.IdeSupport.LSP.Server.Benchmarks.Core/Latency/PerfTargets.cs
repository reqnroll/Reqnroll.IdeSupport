#nullable enable

using System.Collections.Generic;

namespace Reqnroll.IdeSupport.LSP.Server.Benchmarks.Latency;

/// <summary>Whether a performance target is an interactive round-trip (P95) or a batch op (wall-clock).</summary>
public enum PerfTargetKind
{
    /// <summary>Interactive: assert the P95 percentile against the threshold.</summary>
    InteractiveP95,

    /// <summary>Batch/throughput: assert the median (or max) wall-clock against the threshold.</summary>
    Batch,
}

/// <summary>
/// One latency target from the architecture's Performance Requirements. <see cref="Operation"/> matches the operation
/// label used by the benchmark scenarios and the Layer 4 recorder, so field and synthetic numbers
/// line up.
/// </summary>
/// <param name="IncludesFixedDelay">
/// True when the measured number is not pure processing cost but includes a fixed
/// debounce/coalescing window the pipeline deliberately waits out before reacting (e.g. the
/// 500ms debounce in <c>SemanticTokensRefreshHandler</c>/<c>InlayHintRefreshHandler</c>/
/// <c>CodeLensRefreshHandler</c>/<c>FeatureRescanDebouncer</c>). Surfaced as a footnote in the
/// console report so the number isn't mistaken for slow computation.
/// </param>
public sealed record PerfTarget(
    string Operation, double TargetMs, PerfTargetKind Kind, string Description, bool IncludesFixedDelay = false);

/// <summary>
/// The architecture's Performance Requirements table, as code (see docs/architecture/performance.md).
/// The single source of truth for what the benchmark asserts on the reference machine.
/// </summary>
public static class PerfTargets
{
    public static readonly PerfTarget SemanticTokensFull =
        new("textDocument/semanticTokens/full", 100, PerfTargetKind.InteractiveP95, "Semantic tokens from last didChange");

    public static readonly PerfTarget CompletionKeyword =
        new("textDocument/completion#keyword", 50, PerfTargetKind.InteractiveP95, "Keyword completion (F7)");

    public static readonly PerfTarget CompletionStep =
        new("textDocument/completion#step", 150, PerfTargetKind.InteractiveP95, "Step completion (F8)");

    public static readonly PerfTarget DefinitionCacheHit =
        new("textDocument/definition", 100, PerfTargetKind.InteractiveP95, "Go to definition, cache hit (F5)");

    public static readonly PerfTarget PublishDiagnostics =
        new("textDocument/publishDiagnostics", 500, PerfTargetKind.InteractiveP95, "Diagnostics push from end of debounce",
            IncludesFixedDelay: true);

    public static readonly PerfTarget RoslynReDiscovery =
        new("discovery/roslyn-single-cs", 2000, PerfTargetKind.Batch, "Roslyn binding re-discovery, single .cs file");

    public static readonly PerfTarget ReflectionDiscovery =
        new("discovery/reflection-post-build", 10000, PerfTargetKind.Batch, "Reflection binding discovery, post-build");

    public static readonly PerfTarget ColdStartScan =
        new("workspace/cold-start-scan", 30000, PerfTargetKind.Batch, "Initial workspace scan, cold start");

    // Load-only operations: they participate in the editing-session burst to create realistic
    // contention, but the Performance Requirements table publishes no threshold for them, so
    // TargetMs is 0 (rendered "—", never asserted). Not part of <see cref="All"/>.
    public static readonly PerfTarget DocumentSymbol =
        new("textDocument/documentSymbol", 0, PerfTargetKind.InteractiveP95, "Document outline (session load)");

    public static readonly PerfTarget FoldingRange =
        new("textDocument/foldingRange", 0, PerfTargetKind.InteractiveP95, "Folding ranges (session load)");

    // Measured-but-unpublished operations: field-instrumented but no
    // threshold exists yet in the architecture's §9 Performance Requirements table, so TargetMs is
    // 0 (rendered "—", never asserted) until one is proposed and published there. Not part of
    // <see cref="All"/>. Step Rename and Find Unused Step Definitions are workspace-wide operations
    // (Batch-classified — median wall-clock, like the discovery scenarios) rather than a per-request
    // percentile.
    public static readonly PerfTarget StepPrepareRename =
        new("textDocument/prepareRename", 0, PerfTargetKind.InteractiveP95, "Prepare rename validity check (F16)");

    public static readonly PerfTarget RenameTargets =
        new("reqnroll/renameTargets", 0, PerfTargetKind.InteractiveP95, "Rename target picker candidates (F16)");

    public static readonly PerfTarget StepRename =
        new("textDocument/rename", 0, PerfTargetKind.Batch, "Step rename, workspace-wide WorkspaceEdit (F16)");

    public static readonly PerfTarget FindUnusedStepDefinitions =
        new("reqnroll/findUnusedStepDefinitions", 0, PerfTargetKind.Batch, "Find unused step definitions, workspace-wide scan (F15)");

    // The registry/match-cache commit a rename implies runs on the client's confirmation
    // (reqnroll/renameApplied), not inside the measured textDocument/rename request, so
    // StepRename above does not include it. Batch-classified like its discovery-scenario
    // siblings: this is the reparse-on-confirm cost, not a per-request percentile.
    public static readonly PerfTarget RenameApplyCommit =
        new("reqnroll/renameApplied", 0, PerfTargetKind.Batch,
            "Registry/diagnostics reparse cascade triggered by a rename's confirmed apply (#671)");

    public static readonly PerfTarget SemanticTokensDelta =
        new("textDocument/semanticTokens/full/delta", 0, PerfTargetKind.InteractiveP95, "Semantic tokens delta pull");

    // Further handlers with synthetic coverage. Same load-only rationale as above:
    // field-instrumented, no published threshold.
    public static readonly PerfTarget FindStepUsages =
        new("reqnroll/findStepUsages", 0, PerfTargetKind.InteractiveP95, "Find step usages from a .cs binding (F17)");

    public static readonly PerfTarget StepReferences =
        new("textDocument/references", 0, PerfTargetKind.InteractiveP95, "Find references from a .feature step");

    public static readonly PerfTarget FindHooks =
        new("reqnroll/findHooks", 0, PerfTargetKind.InteractiveP95, "Go to hook bindings for a step/scenario");

    // The same step lookup as textDocument/definition (shared StepAtPositionResolver),
    // plus per-binding detail — field-instrumented in FindStepDefinitionsHandler, so it gets synthetic
    // coverage too, keeping field and synthetic labels aligned. Load-only: no published threshold of its own.
    public static readonly PerfTarget FindStepDefinitions =
        new("reqnroll/findStepDefinitions", 0, PerfTargetKind.InteractiveP95,
            "Go to step definition with binding detail (VS results window, VS Code picker, #757)");

    public static readonly PerfTarget StepCodeLens =
        new("textDocument/codeLens", 0, PerfTargetKind.InteractiveP95, "Step code lens on a .cs binding file (F18)");

    // Hook-facing CodeLens/navigation: the operation label carries a
    // "#..." suffix (same convention as the completion variants above) because all three share the
    // raw "textDocument/codeLens"/"reqnroll/findHooks" wire method with an existing target above —
    // without it they'd collide in the report and overwrite each other.
    public static readonly PerfTarget FeatureHookCodeLens =
        new("textDocument/codeLens#feature-hooks", 0, PerfTargetKind.InteractiveP95,
            "Hook-match-count code lens on a .feature file (F18/#269/#372)");

    public static readonly PerfTarget HookMatchCountCodeLens =
        new("textDocument/codeLens#hook-match-count", 0, PerfTargetKind.InteractiveP95,
            "Scenario-match-count code lens on a .cs hook binding (F18/#373)");

    public static readonly PerfTarget FindMatchingScenarios =
        new("reqnroll/findMatchingScenarios", 0, PerfTargetKind.InteractiveP95,
            "Go to matching scenarios from a .cs hook binding (#373)");

    // The one reqnroll/* operation the Run CodeLens bridge depends on; it is field-instrumented via
    // IOperationDurationRecorder in ResolveTestTargetsHandler, so it needs a synthetic counterpart
    // with the same label. Single-request latency only; the
    // WorkspaceReloadContentionScenario-shaped concurrent-callers case lives alongside
    // ResolveTestTargetsContentionScenario.
    public static readonly PerfTarget ResolveTestTargets =
        new("reqnroll/resolveTestTargets", 0, PerfTargetKind.InteractiveP95,
            "Resolve generated test target(s) for a scenario (Run CodeLens, #262/#495)");

    public static readonly PerfTarget DocumentFormatting =
        new("textDocument/formatting", 0, PerfTargetKind.InteractiveP95, "Whole-document Gherkin formatting (F11)");

    public static readonly PerfTarget RangeFormatting =
        new("textDocument/rangeFormatting", 0, PerfTargetKind.InteractiveP95, "Range Gherkin formatting (F11)");

    public static readonly PerfTarget OnTypeFormatting =
        new("textDocument/onTypeFormatting", 0, PerfTargetKind.InteractiveP95, "On-type table formatting (F12)");

    public static readonly PerfTarget InlayHint =
        new("textDocument/inlayHint", 0, PerfTargetKind.InteractiveP95, "Binding-info inlay hints (F23)");

    public static readonly PerfTarget CodeAction =
        new("textDocument/codeAction", 0, PerfTargetKind.InteractiveP95, "Undefined-step quick-fix scaffold (F6)");

    // Indirect/reaction scenarios: not a single request/response — the client sends a trigger
    // (a watched-files change, an edit) and the benchmark waits for the resulting server-initiated
    // push/request, so the measured number includes the pipeline's fixed debounce window (same
    // "from last didChange"-style honesty as PublishDiagnostics). Batch-classified: coarse,
    // workspace-reaction wall-clock, not a per-request percentile.
    public static readonly PerfTarget WatchedFilesReconfig =
        new("workspace/didChangeWatchedFiles#reqnroll.json", 0, PerfTargetKind.Batch,
            "reqnroll.json change reaction (WatchedFilesHandler -> ProjectConfigurationChangedHandler -> re-diagnose)",
            IncludesFixedDelay: true);

    // Project-membership reactions (reqnroll/projectFiles). Each is a notification with no response, so
    // these too wait for the server-initiated push that ends the reaction. Same "#..." suffix convention
    // as above, since all three share the one wire method.
    public static readonly PerfTarget MembershipBaseline =
        new("reqnroll/projectFiles#baseline", 0, PerfTargetKind.Batch,
            "Membership baseline -> full feature-file reconcile (closed-file scan + open reparse) -> code lens refresh");

    public static readonly PerfTarget MembershipFeatureDelta =
        new("reqnroll/projectFiles#delta-feature", 0, PerfTargetKind.Batch,
            "Membership delta for a feature file -> incremental reconcile -> debounced closed-file rescan -> code lens refresh",
            IncludesFixedDelay: true);

    public static readonly PerfTarget MembershipBindingRemoved =
        new("reqnroll/projectFiles#delta-binding-removed", 0, PerfTargetKind.Batch,
            "Binding file removed from the project -> registry purge + reconcile -> step reported undefined");

    public static readonly PerfTarget SemanticTokensRefresh =
        new("workspace/semanticTokens/refresh", 0, PerfTargetKind.Batch, "Server-initiated semantic tokens refresh push",
            IncludesFixedDelay: true);

    public static readonly PerfTarget InlayHintRefresh =
        new("workspace/inlayHint/refresh", 0, PerfTargetKind.Batch, "Server-initiated inlay hint refresh push",
            IncludesFixedDelay: true);

    // Code lens's own refresh push (CodeLensRefreshHandler / workspace/codeLens/refresh) follows the
    // exact same debounced-push shape as the two sibling refresh pushes above, so it is measured the
    // same way.
    public static readonly PerfTarget CodeLensRefresh =
        new("workspace/codeLens/refresh", 0, PerfTargetKind.Batch, "Server-initiated code lens refresh push",
            IncludesFixedDelay: true);

    // Live structural-validation diagnostics on .cs binding methods (non-static,
    // async void, malformed step/tag expression); the sibling PublishDiagnostics target above
    // only exercises a .feature document's diagnostics push.
    // Same "#..." wire-method-collision-avoidance suffix convention as the completion/codeLens
    // variants above.
    public static readonly PerfTarget CSharpDiagnosticsPush =
        new("textDocument/publishDiagnostics#cs-binding", 0, PerfTargetKind.InteractiveP95,
            "Diagnostics push from a .cs binding structural-validation edit (#514/#516)");

    // CSharpBindingDiscoveryService.UpdateFromSourceAsync's staleness short-circuit for
    // rapid .cs typing (mirrors the Gherkin-side one); SessionScenario's supersede/cancel burst
    // only ever edits .feature documents, so this scenario covers the .cs side. Batch-classified
    // like its sibling discovery scenarios: coarse wall-clock, not a per-request percentile.
    public static readonly PerfTarget CSharpRapidEditBurst =
        new("discovery/roslyn-rapid-cs-burst", 0, PerfTargetKind.Batch,
            "Roslyn re-discovery after a rapid burst of superseded .cs edits (staleness short-circuit, #531)");

    // The LSP-server test-outcome pipeline has a request surface, an
    // out-of-band TCP ingest path and two stateful singletons; both handlers are
    // field-instrumented via IOperationDurationRecorder, so each field label needs a
    // synthetic counterpart (as for reqnroll/resolveTestTargets). Same measured-but-unpublished convention as everything above
    // (TargetMs 0, rendered "—", never asserted) until §9 publishes a threshold.
    //
    // The "#..." suffix convention (as with the completion/codeLens variants) is what keeps
    // getOutcome's two genuinely different cost shapes apart — a dictionary hit does a container
    // stat plus row sort plus DTO build, a miss skips the stat entirely — while GetTestOutcome
    // below keeps the bare wire-method label the handler actually emits via Measure(), so the
    // field label and the synthetic label still line up 1:1.
    public static readonly PerfTarget GetTestOutcome =
        new("reqnroll/testOutcomes/getOutcome", 0, PerfTargetKind.InteractiveP95,
            "Test outcome lookup for a Run CodeLens, aggregate over both variants (#700/#714)");

    public static readonly PerfTarget GetTestOutcomeFound =
        new("reqnroll/testOutcomes/getOutcome#found", 0, PerfTargetKind.InteractiveP95,
            "Outcome lookup for a method the store knows (container stat + row sort + DTO build)");

    public static readonly PerfTarget GetTestOutcomeNotFound =
        new("reqnroll/testOutcomes/getOutcome#not-found", 0, PerfTargetKind.InteractiveP95,
            "Outcome lookup for an unknown method (dictionary miss, no container stat)");

    // The first call binds a loopback socket and starts the accept loop, and VS blocks a
    // *synchronous* VSTest AddRunSettings callback on this round trip (5s bound) — so the
    // scenario reports that first-call cost separately from the steady-state GUID mint.
    public static readonly PerfTarget RegisterTestRun =
        new("reqnroll/testOutcomes/registerRun", 0, PerfTargetKind.InteractiveP95,
            "Mint a test-run registration for the injected runsettings (steady-state; first-call socket bind reported separately)");

    public static readonly PerfTarget TestOutcomesIngestBurst =
        new("testOutcomes/ingest#results-burst", 0, PerfTargetKind.Batch,
            "Wall-clock from runStart to runComplete for N synthetic results over one loopback connection, plus the trailing Save");

    // Same shape as workspace/codeLens/refresh: the measured number includes the listener's own
    // 250ms throttle, which is deliberately not the shared 500ms debouncer.
    public static readonly PerfTarget TestOutcomesChanged =
        new("reqnroll/testOutcomes/changed", 0, PerfTargetKind.Batch,
            "First result recorded -> server-initiated testOutcomes/changed push (ingest throttle)",
            IncludesFixedDelay: true);

    public static readonly PerfTarget TestOutcomesPersistenceLoad =
        new("testOutcomes/persistence#load", 0, PerfTargetKind.Batch,
            "Cold Load of a large persisted outcome file on the session's first outcome lookup");

    public static readonly PerfTarget TestOutcomesPersistenceSave =
        new("testOutcomes/persistence#save", 0, PerfTargetKind.Batch,
            "Post-run merge + write of the same large persisted outcome file");

    /// <summary>All performance targets, in table order.</summary>
    public static readonly IReadOnlyList<PerfTarget> All = new[]
    {
        SemanticTokensFull, CompletionKeyword, CompletionStep, DefinitionCacheHit, PublishDiagnostics,
        RoslynReDiscovery, ReflectionDiscovery, ColdStartScan,
    };
}
