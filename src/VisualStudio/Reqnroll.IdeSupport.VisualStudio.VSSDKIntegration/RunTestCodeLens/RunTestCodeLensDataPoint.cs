#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.CodeLens;
using Microsoft.VisualStudio.Language.CodeLens.Remoting;
using Microsoft.VisualStudio.Threading;
using Reqnroll.IdeSupport.Common.Logging;

namespace Reqnroll.IdeSupport.VisualStudio.RunTestCodeLens;

/// <summary>
/// A single Run CodeLens data point (Test-Runner-Integration-Design ("Run and Debug per IDE" and "Recognising a failed step")): resolves the "Run" label and,
/// on request, wires the Details popup's Run/Debug actions to VS's own internal Test Explorer
/// commands via <see cref="TestExplorerCommandIds"/> — no VS-specific run/debug invocation logic is
/// needed, Test Explorer does the actual work once handed the right <c>TestMethodIdentifier</c>s
/// (built by <see cref="TestWindowInternal"/>).
/// </summary>
/// <remarks>
/// Runs out-of-process; reaches the LSP bridge via <see cref="ICodeLensCallbackService"/> calling
/// back into <see cref="RunTestCodeLensCallbackListener"/> (see <see cref="RunTestCodeLensDataPointProvider"/>'s
/// remarks). <b>Deadlock avoidance</b> follows the exact pattern <c>HookCodeLensDataPoint</c>
/// documents at length (found live via a captured process dump): VS blocks the
/// UI thread synchronously on <see cref="GetDetailsAsync"/> without pumping the message queue, so
/// that method must never make its own callback round-trip. <see cref="GetDataAsync"/> — which
/// always runs first, on a normal async path — pre-fetches and caches the resolved
/// <see cref="RunTestMethodId"/> set here; <see cref="GetDetailsAsync"/> only reads the cache.
/// </remarks>
internal sealed class RunTestCodeLensDataPoint : IAsyncCodeLensDataPoint
{
    private readonly ICodeLensCallbackService _callbackService;
    private readonly string _fileUri;
    private readonly int _line;
    private readonly IIdeSupportLogger _logger;

    private IReadOnlyList<RunTestMethodId> _cachedMethods = Array.Empty<RunTestMethodId>();
    private RunTestOutcomeEntry? _cachedOutcome;

    public RunTestCodeLensDataPoint(CodeLensDescriptor descriptor, ICodeLensCallbackService callbackService, string fileUri, int line, IIdeSupportLogger logger)
    {
        Descriptor = descriptor;
        _callbackService = callbackService;
        _fileUri = fileUri;
        _line = line;
        _logger = logger;
    }

    /// <inheritdoc />
    public CodeLensDescriptor Descriptor { get; }

    /// <inheritdoc />
    /// <remarks>Never raised in this first pass — same reasoning as <c>HookCodeLensDataPoint</c>: no disposal hook exists to safely unsubscribe from a shared invalidation source, and labels still refresh naturally whenever CodeLens re-creates data points.</remarks>
    public event AsyncEventHandler? InvalidatedAsync { add { } remove { } }

    /// <inheritdoc />
    public async Task<CodeLensDataPointDescriptor> GetDataAsync(CodeLensDescriptorContext descriptorContext, CancellationToken token)
    {
        IReadOnlyList<RunTestTargetEntry> onThisLine;
        try
        {
            _logger.LogVerbose($"RunTestCodeLensDataPoint: GetDataAsync — invoking {RunTestCodeLensCallbackListener.GetTargetsForLineMethod} for {_fileUri} line={_line}");
            onThisLine = await _callbackService
                .InvokeAsync<IReadOnlyList<RunTestTargetEntry>>(this, RunTestCodeLensCallbackListener.GetTargetsForLineMethod, new object[] { _fileUri, _line }, token)
                .ConfigureAwait(false);
            _logger.LogVerbose($"RunTestCodeLensDataPoint: GetDataAsync — callback returned {onThisLine.Count} entr{(onThisLine.Count == 1 ? "y" : "ies")} for {_fileUri} line={_line}");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // Must be logged: this catch is the only place a failure in the OOP-to-devenv.exe callback
            // round trip (ServiceHub activation, RPC/serialization fault, etc.) can surface, and
            // swallowing it would leave the lens rendered forever in its unresolved/loading state with
            // no trace of why (symptom: no Details popup ever appears on click).
            _logger.LogException(ex, $"RunTestCodeLensDataPoint: GetDataAsync — callback to {RunTestCodeLensCallbackListener.GetTargetsForLineMethod} failed for {_fileUri} line={_line}");
            onThisLine = Array.Empty<RunTestTargetEntry>();
        }

        if (onThisLine.Count == 0)
        {
            _logger.LogVerbose($"RunTestCodeLensDataPoint: GetDataAsync — no target resolved for line={_line} in {_fileUri}.");
            _cachedMethods = Array.Empty<RunTestMethodId>();
            // Clear alongside _cachedMethods: a stale entry here would leave GetDetailsAsync
            // rendering a previous outcome's row table for a line that just resolved to no target at
            // all (fresh-eyes review finding — this can happen on a transient failure of the callback
            // above, not just a genuinely deleted scenario).
            _cachedOutcome = null;
            return new CodeLensDataPointDescriptor { Description = string.Empty };
        }

        // Row-tests targets share one method — collapsing to distinct (assembly, type, method)
        // tuples means "run this scenario" and "run all examples" (row-tests mode) are the same
        // single-element list, matching Test-Runner-Integration-Design ("Scenario Outlines", the "free" case). For individual-methods mode
        // (allowRowTests = false) this naturally becomes a multi-element array, the same shape the
        // Feature/Rule container lens already sends (Test-Runner-Integration-Design, "Scenario Outlines"); the server resolver
        // supplies every variant method. Live confirmation that Test Explorer runs every
        // element for an individual-methods Outline is still outstanding.
        _cachedMethods = onThisLine
            .Select(e => RunTestMethodId.Create(e.OutputAssemblyPath, e.DeclaringTypeFullName, e.MethodName))
            .Distinct()
            .ToList();

        // "Scenarios" (plural) for a Scenario Outline — running it runs every Examples: row, not a
        // single case — "Scenario" for a plain scenario. All entries on one line share the same
        // IsScenarioOutline value (they come from a single symbol node), so the first is enough.
        var label = onThisLine[0].IsScenarioOutline ? "▶ Run Scenarios" : "▶ Run Scenario";

        // Pass/fail glyph. Source of truth is the LSP server's TestOutcomeStore, fed by the bundled
        // VSTest logger (implementation plan §4.2) — it sees every result of an IDE-triggered run, including
        // each Scenario Outline row. Only when the store has never heard of a given method
        // (no run yet this session, or a project the logger can't reach — e.g. Microsoft.Testing.Platform)
        // do we fall back to RunTestOutcomeBridge's reflection into VS's own TestStore, which degrades
        // to "no glyph" on any failure. Every cached method is resolved and combined via
        // AggregateOutcomes: consulting only _cachedMethods[0] would let a Feature/Rule "Run Scenarios"
        // lens render green while a later scenario's failure never reached the glyph.
        var perMethodOutcomes = new List<RunTestOutcomeEntry?>(_cachedMethods.Count);
        foreach (var method in _cachedMethods)
            perMethodOutcomes.Add(await ResolveMethodOutcomeAsync(method, token).ConfigureAwait(false));

        _cachedOutcome = AggregateOutcomes(perMethodOutcomes);

        ImageId? imageId = _cachedOutcome switch
        {
            // A run naming one of these methods is in flight: VS's own lens shows a spinner here.
            { IsRunning: true } => ToImageId(KnownMonikers.StatusRunning),
            not null when RunTestOutcomeBridge.ParseOutcome(_cachedOutcome.Aggregate) is { } resolved => RunTestOutcomeBridge.ToImageId(resolved),
            _ => null,
        };
        var outcomeSource = _cachedOutcome is null
            ? "(none)"
            : _cachedOutcome.IsRunning ? "running" : _cachedOutcome.Aggregate;

        _logger.LogVerbose($"RunTestCodeLensDataPoint: GetDataAsync — resolved {_cachedMethods.Count} method(s) for line={_line}, label='{label}', outcome={outcomeSource}");

        // Pre-fetch/cache now (see this type's remarks) — nothing further to resolve for GetDetailsAsync.
        return new CodeLensDataPointDescriptor { Description = label, TooltipText = BuildTooltip(_cachedOutcome), ImageId = imageId };
    }

    /// <summary>
    /// The lens's own inline hover text. Left unset (VS falls back to its generic keybinding hint,
    /// e.g. "Alt+1") when there's no outcome yet to summarize — that's the correct "nothing to say"
    /// state, not a bug. When there is one, this is the only place the failure detail
    /// (<see cref="BuildOutcomeTable"/> renders the same data per-row, but only inside the Details
    /// popup a click opens) reaches the hover a user sees without clicking through.
    /// </summary>
    internal static string? BuildTooltip(RunTestOutcomeEntry? outcome)
    {
        if (outcome is null || outcome.Rows.Count == 0)
            return null;

        var failing = outcome.Rows.FirstOrDefault(r => string.Equals(r.Outcome, "Failed", StringComparison.OrdinalIgnoreCase));
        if (failing is null)
            return outcome.Aggregate;

        var stepDetail = failing.FailedStepText is null
            ? string.Empty
            : $": {failing.FailedStepText} ({DescribeStepOutcome(failing.FailedStepOutcome)})";
        var message = string.IsNullOrEmpty(failing.ErrorMessage) ? string.Empty : $" — {failing.ErrorMessage}";
        return $"{outcome.Aggregate}{stepDetail}{message}";
    }

    /// <inheritdoc />
    public Task<CodeLensDetailsDescriptor> GetDetailsAsync(CodeLensDescriptorContext descriptorContext, CancellationToken token)
    {
        // Always populated by GetDataAsync (see this type's remarks) — on the normal click path
        // this makes no further cross-process call, which is what keeps the UI thread from
        // deadlocking. An empty array is the correct answer if this line had no resolved target.
        var methods = _cachedMethods;

        var commands = new List<CodeLensDetailPaneCommand>();
        if (methods.Count > 0 && TryCreateCommandArgument(methods) is { } testMethodIdentifiers)
        {
            commands.Add(BuildCommand("Run", TestExplorerCommandIds.RunCommandId, testMethodIdentifiers));
            commands.Add(BuildCommand("Debug", TestExplorerCommandIds.DebugCommandId, testMethodIdentifiers));
            // Reveals the test in the Test Explorer tool window — the
            // supported way to reach the native pass/fail glyph and run history VS's own
            // TestStatusProvider CodeLens already shows on the generated .feature.cs method,
            // without this extension needing the internal ICodeLensTestInformationService itself.
            commands.Add(BuildCommand("Show in Test Explorer", TestExplorerCommandIds.SyncCommandId, testMethodIdentifiers));
        }

        // Per-row outcome table (implementation plan Phase 2): one entry per test case the logger
        // reported for this method — one per Examples row for an outline — with the failing step
        // Reqnroll's own trace attributes the failure to (not the last step, which is what the stack
        // trace would say). Empty when no run has reported this method this session.
        var (headers, entries) = BuildOutcomeTable(_cachedOutcome);

        _logger.LogVerbose($"RunTestCodeLensDataPoint: GetDetailsAsync — line={_line}, cachedMethods={methods.Count}, commands={commands.Count}, rows={entries.Count}");

        return Task.FromResult(new CodeLensDetailsDescriptor
        {
            Headers = headers,
            Entries = entries,
            PaneNavigationCommands = commands,
        });
    }

    internal static (IReadOnlyList<CodeLensDetailHeaderDescriptor> Headers, IReadOnlyList<CodeLensDetailEntryDescriptor> Entries) BuildOutcomeTable(RunTestOutcomeEntry? outcome)
    {
        if (outcome is null || outcome.Rows.Count == 0)
            return (Array.Empty<CodeLensDetailHeaderDescriptor>(), Array.Empty<CodeLensDetailEntryDescriptor>());

        var headers = new[]
        {
            new CodeLensDetailHeaderDescriptor { UniqueName = "example",    DisplayName = "Example",     Width = 0.35 },
            new CodeLensDetailHeaderDescriptor { UniqueName = "outcome",    DisplayName = "Outcome",     Width = 0.12 },
            new CodeLensDetailHeaderDescriptor { UniqueName = "duration",   DisplayName = "Duration",    Width = 0.10 },
            new CodeLensDetailHeaderDescriptor { UniqueName = "failedStep", DisplayName = "Failed step", Width = 0.43 },
        };

        var entries = outcome.Rows.Select(row =>
        {
            var failedStep = row.FailedStepText is null
                ? string.Empty
                : $"{row.FailedStepText} ({DescribeStepOutcome(row.FailedStepOutcome)}, step {row.FailedStepIndex + 1} of {row.StepCount})";
            return new CodeLensDetailEntryDescriptor
            {
                Fields = new[]
                {
                    new CodeLensDetailEntryField { Text = row.DisplayName },
                    new CodeLensDetailEntryField { Text = row.Outcome },
                    new CodeLensDetailEntryField { Text = FormatDuration(row.DurationMs) },
                    new CodeLensDetailEntryField { Text = failedStep },
                },
                Tooltip = row.ErrorMessage ?? row.DisplayName,
            };
        }).ToList();

        return (headers, entries);
    }

    private static ImageId ToImageId(ImageMoniker moniker) => new(moniker.Guid, moniker.Id);

    private static string DescribeStepOutcome(string? stepOutcome) => stepOutcome switch
    {
        "Error" => "threw",
        "BindingError" => "binding error",
        "Undefined" => "undefined step",
        null => "failed",
        _ => stepOutcome,
    };

    private static string FormatDuration(double milliseconds)
        => milliseconds >= 1000
            ? (milliseconds / 1000).ToString("0.0 s", System.Globalization.CultureInfo.InvariantCulture)
            : milliseconds.ToString("0 ms", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Asks the LSP server's <c>TestOutcomeStore</c> (via the same OOP→in-proc→LSP callback channel as
    /// target resolution) for this method's last-known outcome. Null on "unknown" <em>and</em> on any failure —
    /// the caller then consults the reflection bridge, so a broken callback never costs the glyph.
    /// </summary>
    private async Task<RunTestOutcomeEntry?> TryGetStoredOutcomeAsync(RunTestMethodId method, CancellationToken token)
    {
        try
        {
            return await _callbackService
                .InvokeAsync<RunTestOutcomeEntry?>(this, RunTestCodeLensCallbackListener.GetOutcomeMethod,
                    new object[] { method.OutputFilePath, method.ManagedType, method.ManagedMethod }, token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogException(ex, $"RunTestCodeLensDataPoint: {RunTestCodeLensCallbackListener.GetOutcomeMethod} failed for {method.ManagedType}.{method.ManagedMethod}; falling back to the bridge");
            return null;
        }
    }

    /// <summary>
    /// Resolves one method's outcome: the store first, falling back to <see cref="RunTestOutcomeBridge"/>
    /// exactly as a single-method lens does. A stale store entry (see
    /// <c>RunTestCodeLensCallbackListener.IsStale</c>'s remarks) returns <see langword="null"/> — say
    /// nothing rather than something outdated — without consulting the bridge, which would just repeat
    /// VS's own possibly-stale TestStore value.
    /// </summary>
    private async Task<RunTestOutcomeEntry?> ResolveMethodOutcomeAsync(RunTestMethodId method, CancellationToken token)
    {
        var stored = await TryGetStoredOutcomeAsync(method, token).ConfigureAwait(false);
        if (stored is { IsRunning: true })
            return stored;
        if (stored is { IsStale: true })
            return null;
        if (stored is not null)
            return stored;

        var bridged = await RunTestOutcomeBridge.TryGetOutcomeAsync(method, token).ConfigureAwait(false);
        return bridged is { } resolvedOutcome
            ? new RunTestOutcomeEntry(resolvedOutcome.ToString(), Array.Empty<RunTestOutcomeRow>(), DateTime.UtcNow)
            : null;
    }

    /// <summary>
    /// Combines every cached method's outcome the same worst-wins way Test Explorer aggregates a
    /// hierarchical (Feature/Rule/class) node: a run in flight always wins (spinner); otherwise any
    /// failure wins (red); otherwise an unresolved method (not yet run, or stale) means say nothing
    /// rather than a false green; otherwise Skipped beats Passed; Passed only when every method agrees.
    /// Needed because consulting only <c>_cachedMethods[0]</c> would let a Feature/Rule "Run Scenarios"
    /// lens render green while a later scenario's failure never reached the glyph.
    /// </summary>
    internal static RunTestOutcomeEntry? AggregateOutcomes(IReadOnlyList<RunTestOutcomeEntry?> outcomes)
    {
        if (outcomes.Count == 0)
            return null;

        var running = outcomes.FirstOrDefault(o => o is { IsRunning: true });
        if (running is not null)
            return running;

        if (outcomes.Any(o => o is null))
            return null;

        var aggregate =
            outcomes.Any(o => string.Equals(o!.Aggregate, "Failed", StringComparison.OrdinalIgnoreCase)) ? "Failed" :
            outcomes.All(o => string.Equals(o!.Aggregate, "Passed", StringComparison.OrdinalIgnoreCase)) ? "Passed" :
            outcomes.Any(o => string.Equals(o!.Aggregate, "Skipped", StringComparison.OrdinalIgnoreCase)) ? "Skipped" :
            "None";

        var rows = outcomes.SelectMany(o => o!.Rows).ToList();
        var lastUpdatedUtc = outcomes.Max(o => o!.LastUpdatedUtc);
        return new RunTestOutcomeEntry(aggregate, rows, lastUpdatedUtc);
    }

    /// <summary>
    /// The <c>TestMethodIdentifier[]</c> Test Explorer's commands take, or <see langword="null"/> when
    /// <see cref="TestWindowInternal"/> can't build one in this process. The lens then offers no commands
    /// but still shows its label, glyph and outcome table. Runs in-process only (reflection), so it's
    /// safe on the <see cref="GetDetailsAsync"/> path.
    /// </summary>
    private Array? TryCreateCommandArgument(IReadOnlyList<RunTestMethodId> methods)
    {
        try
        {
            return TestWindowInternal.CreateTestMethodIdentifierArray(methods);
        }
        catch (Exception ex)
        {
            _logger.LogException(ex, $"RunTestCodeLensDataPoint: GetDetailsAsync — could not create Test Explorer's method identifiers for line={_line}; offering no Run/Debug commands");
            return null;
        }
    }

    private static CodeLensDetailPaneCommand BuildCommand(string displayName, int commandId, Array testMethodIdentifiers) =>
        new()
        {
            CommandDisplayName = displayName,
            CommandId = new CodeLensDetailEntryCommand
            {
                CommandSet = TestExplorerCommandIds.CommandSet,
                CommandId = commandId,
            },
            CommandArgs = new object[] { testMethodIdentifiers },
        };
}
