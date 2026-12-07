using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Logging;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;

/// <summary>
/// Per-project <see cref="IBindingRegistryProvider"/> backed by
/// <see cref="ConnectorDiscoveryService"/>.
/// <para>
/// One instance lives in <see cref="LspReqnrollProject.Properties"/> (keyed by
/// <c>typeof(ConnectorBindingRegistryProvider)</c>), created by
/// <see cref="BindingRegistryProviderRouter"/> when a project is discovered.
/// </para>
/// <para>
/// Discovery runs are debounced (500 ms) and cancellable: calling
/// <see cref="TriggerRefresh"/> while a run is in flight cancels it and starts a fresh one.
/// When a run succeeds the last-good registry is replaced atomically and
/// <see cref="BindingRegistryChanged"/> is raised.  When a run fails the last-good registry
/// is kept and an error is logged; the registry is never replaced with
/// <see cref="ProjectBindingRegistry.Invalid"/> after it has been successfully populated once.
/// </para>
/// <para>
/// When a run fails, or cannot run because the project has not been built yet, the provider falls
/// back to source-level (Roslyn) discovery for every project binding file the registry has no
/// bindings for, so the project is not left without bindings until each file is opened. Files the
/// registry already covers keep their bindings, so a last-good connector result is never replaced.
/// </para>
/// </summary>
public sealed class ConnectorBindingRegistryProvider : IBindingRegistryProvider, IDisposable
{
    private const int DebounceMilliseconds = 500;

    private readonly LspReqnrollProject _project;
    private readonly IConnectorDiscoveryService _discoveryService;
    private readonly IIdeSupportLogger _logger;
    private readonly ILspTelemetryService? _telemetryService;
    private readonly IProjectFeatureFileLookup? _featureFileLookup;
    private readonly IBindingSourceFileProvider? _sourceFileProvider;
    private readonly IClientOutputLog? _clientOutputLog;

    // Last-good state.  Volatile so readers always see the latest write.
    private volatile ProjectBindingRegistry _current = ProjectBindingRegistry.Invalid;
    private string _lastHash = string.Empty;
    private bool _isFirstRun = true;

    // Distinct from "_current is populated": _current can also become non-Invalid via a Roslyn
    // per-file patch (ApplyRoslynFileUpdateAsync), e.g. from textDocument/didOpen on an unbuilt
    // project. This tracks specifically whether the out-of-process connector has ever
    // successfully loaded real bindings from a compiled DLL (RunDiscoveryAsync's non-hash-match
    // path) -- see HasSuccessfulConnectorRun's remarks.
    private volatile bool _hasSuccessfulConnectorRun;

    // Serialises the read-modify-write on _current so two concurrent ApplyRoslynFileUpdateAsync
    // calls (e.g. didChange edits on different files) don't silently drop each other's changes,
    // and coordinates with RunDiscoveryAsync's _current write on the connector-run path.
    private readonly SemaphoreSlim _currentLock = new(1, 1);

    // In-flight run guard.
    private readonly object _cts_lock = new();
    private CancellationTokenSource? _cts;

    // The discovery inputs (ConnectorDiscoveryService.ComputeHash) the in-flight run was scheduled
    // for, and that run's token; null when no run is pending or running. Guarded by _cts_lock. Lets
    // TriggerRefresh recognise a no-change re-send (same inputs, run not finished) and not restart
    // discovery.
    private string? _inFlightStamp;
    private CancellationToken _inFlightToken;
    private readonly IFileSystemForIDE _fileSystem;

    // bool arg = isFullReplacement: true for connector runs, false for Roslyn per-file patches.
    private event EventHandler<bool>? _bindingRegistryChanged;

    /// <summary>
    /// Creates a provider backed by the default connector-based discovery service
    /// (generic/custom connector selected per project configuration). This is the single place
    /// that wiring happens, so callers (e.g. <see cref="BindingRegistryProviderRouter"/>) never
    /// need to construct <see cref="ConnectorDiscoveryService"/>/<see cref="OutProcReqnrollConnectorFactory"/>
    /// themselves.
    /// </summary>
    public ConnectorBindingRegistryProvider(
        LspReqnrollProject project, IIdeSupportLogger logger, IFileSystemForIDE? fileSystem = null,
        ILspTelemetryService? telemetryService = null, IProjectFeatureFileLookup? featureFileLookup = null,
        IBindingSourceFileProvider? sourceFileProvider = null, IClientOutputLog? clientOutputLog = null)
        : this(project, CreateDefaultDiscoveryService(logger, fileSystem, featureFileLookup), logger, telemetryService,
            featureFileLookup, fileSystem, sourceFileProvider, clientOutputLog)
    {
    }

    // featureFileLookup reaches the Reqnroll-test-project gate in ConnectorDiscoveryService: it is
    // how a *linked* feature file, owned by the project but living outside its folder, still counts.
    // Null degrades the gate to the project-folder walk, which is what a caller that
    // has no membership index (tests) gets.
    private static IConnectorDiscoveryService CreateDefaultDiscoveryService(
        IIdeSupportLogger logger, IFileSystemForIDE? fileSystem, IProjectFeatureFileLookup? featureFileLookup) =>
        new ConnectorDiscoveryService(logger, new OutProcReqnrollConnectorFactory(logger),
            fileSystem ?? new FileSystemForIDE(), featureFileLookup);

    /// <summary>
    /// Creates a provider backed by a caller-supplied discovery service.  Used by tests to
    /// substitute discovery so the debounce/cancellation/swap behaviour can be verified in
    /// isolation from the out-of-process connector.
    /// </summary>
    public ConnectorBindingRegistryProvider(
        LspReqnrollProject project,
        IConnectorDiscoveryService discoveryService,
        IIdeSupportLogger logger)
        : this(project, discoveryService, logger, null)
    {
    }

    /// <summary>
    /// Creates a provider backed by a caller-supplied discovery service and telemetry service.
    /// </summary>
    /// <param name="sourceFileProvider">
    /// Supplies the project's binding source files for the source-level fallback after a failed or
    /// not-yet-possible connector run; <see langword="null"/> disables the fallback.
    /// </param>
    /// <param name="clientOutputLog">
    /// Where a failed connector run is reported to the user; <see langword="null"/> reports it in the
    /// server log only.
    /// </param>
    public ConnectorBindingRegistryProvider(
        LspReqnrollProject project,
        IConnectorDiscoveryService discoveryService,
        IIdeSupportLogger logger,
        ILspTelemetryService? telemetryService,
        IProjectFeatureFileLookup? featureFileLookup = null,
        IFileSystemForIDE? fileSystem = null,
        IBindingSourceFileProvider? sourceFileProvider = null,
        IClientOutputLog? clientOutputLog = null)
    {
        _featureFileLookup = featureFileLookup;
        _sourceFileProvider = sourceFileProvider;
        _clientOutputLog = clientOutputLog;
        _fileSystem       = fileSystem ?? new FileSystemForIDE();
        _project          = project;
        _logger           = logger;
        _discoveryService = discoveryService;
        _telemetryService = telemetryService;
    }

    // ── IBindingRegistryProvider ──────────────────────────────────────────────

    /// <inheritdoc/>
    public ProjectBindingRegistry Current => _current;

    /// <summary>
    /// True once the out-of-process connector has successfully loaded real bindings from a
    /// compiled DLL at least once (a genuine registry swap in <see cref="RunDiscoveryAsync"/>, not
    /// its hash-match no-op path). Deliberately narrower than "<see cref="Current"/> is populated":
    /// <see cref="ApplyRoslynFileUpdateAsync"/> can populate <see cref="Current"/> too, from a live
    /// Roslyn per-file patch, which is exactly the case (an unbuilt project, no compiled DLL yet)
    /// where the caller of this property still needs to keep relying on that path.
    /// </summary>
    /// <remarks>
    /// Used by <see cref="Discovery.CSharpBindingDiscoveryService.UpdateFromSourceAsync"/> to skip
    /// a redundant source-level parse on <c>textDocument/didOpen</c> once the connector has already
    /// covered the project — confirmed live to otherwise re-parse the exact same unedited file
    /// twice within seconds. VS Code specifically relies on the un-gated path staying
    /// available before this becomes true: its extension only ever runs a design-time MSBuild
    /// evaluation, never an actual build, so a freshly cloned, not-yet-built project can go its
    /// entire first session with this property false.
    /// </remarks>
    public bool HasSuccessfulConnectorRun => _hasSuccessfulConnectorRun;

    /// <inheritdoc/>
    public event EventHandler<bool>? BindingRegistryChanged
    {
        add    => _bindingRegistryChanged += value;
        remove => _bindingRegistryChanged -= value;
    }

    // ── Public control ────────────────────────────────────────────────────────

    /// <summary>
    /// Schedules a debounced discovery run.  Any in-flight run is cancelled immediately;
    /// the new run starts after <c>500 ms</c> to absorb rapid successive triggers (e.g.
    /// several output files being written by a build).
    /// <para>
    /// A trigger is skipped when a run for the very same inputs (output assembly path and last-write
    /// time, and <c>reqnroll.json</c> content) is still pending or running: the in-flight run will
    /// already see exactly what this trigger would, so restarting it would only throw its work away
    /// (and the connector process it launched cannot be cancelled). A rebuilt assembly or an edited
    /// <c>reqnroll.json</c> has a new stamp and always restarts.
    /// </para>
    /// </summary>
    public void TriggerRefresh()
    {
        var stamp = TryGetInputStamp();

        CancellationTokenSource? oldCts;
        var newCts = new CancellationTokenSource();
        // Captured immediately after construction, before newCts is published to _cts below --
        // a concurrent Dispose() races this method solely through _cts_lock, and Dispose() calls
        // Cancel()/Dispose() on the CTS it reads *outside* that lock. Reading newCts.Token itself
        // after publishing (the previous shape) could therefore observe an already-disposed CTS
        // and throw ObjectDisposedException; the token value obtained here stays valid to pass to
        // Task.Run regardless of what happens to newCts afterward.
        var token = newCts.Token;

        lock (_cts_lock)
        {
            if (stamp != null && stamp == _inFlightStamp)
            {
                _logger.LogVerbose(
                    $"[{_project.ProjectName}] Discovery already in flight for the same inputs; " +
                    "ignoring duplicate trigger.");
                newCts.Dispose();
                return;
            }

            oldCts = _cts;
            _cts   = newCts;
            _inFlightStamp = stamp;
            _inFlightToken = token;
        }

        oldCts?.Cancel();
        oldCts?.Dispose();

        _ = Task.Run(() => RunDiscoveryAsync(token), token);
    }

    /// <summary>
    /// Applies an immediate, source-level (Roslyn) binding update for a single C# file on top of
    /// the current registry, replacing only that file's step definitions and hooks (Roslyn/C#
    /// source-level binding discovery).
    /// </summary>
    /// <param name="file">The file's path and current source text.</param>
    /// <param name="notify">
    /// Whether to raise <see cref="BindingRegistryChanged"/> when the patch actually changes
    /// something. Pass <see langword="false"/> when the caller is itself a sub-step of a larger,
    /// already-coordinated flow that will reparse and notify unconditionally once it's done --
    /// e.g. <c>BindingRegistryChangedHandler.RediscoverCsFilesAsync</c>'s post-connector-run
    /// overlay. Reconciling Roslyn-parsed source on top of the connector's
    /// reflection-based extraction of the same, unedited file routinely trips
    /// <see cref="ProjectBindingRegistry.HasExpressionChanges"/> below even with zero real edits
    /// (the two extraction methods aren't guaranteed byte-identical), so notifying there fired a
    /// second, fully independent <c>BindingRegistryChangedNotification</c> that redundantly
    /// reparsed every open feature file a second time -- confirmed live as part of a ~10s pileup
    /// per startup discovery run. Discovering the binding files a membership delta added, and purging
    /// those it removed, also pass <see langword="false"/>, because their caller reconciles each
    /// affected project once per delta. So does re-reading the files changed on disk, which calls
    /// <see cref="NotifyPatched"/> once per project afterwards.
    /// Every other caller should keep the default: a live edit (or a file deletion reported by the
    /// file watcher) is not covered by any other notify path, so it must raise the event itself.
    /// </param>
    /// <remarks>
    /// This is the in-process counterpart to the out-of-process reflection connector: it gives
    /// instant feedback as the user edits a step-definition file, without waiting for a build.
    /// The patch is layered on top of <see cref="Current"/> and intentionally does <b>not</b>
    /// advance the connector's last-good hash, so the next successful connector run (after a real
    /// build or a <c>reqnroll.json</c> edit, whose input hash differs) replaces the whole registry
    /// with the connector's result. If neither has happened, the connector run is a hash-match no-op
    /// and the Roslyn patch survives.
    /// </remarks>
    public async Task ApplyRoslynFileUpdateAsync(CSharpStepDefinitionFile file, bool notify = true)
    {
        await _currentLock.WaitAsync().ConfigureAwait(false);
        ProjectBindingRegistry updated;
        ProjectBindingRegistry previous;
        try
        {
            previous = _current;
            updated = await previous.ReplaceBindings(file, msg => _logger.LogInfo(msg)).ConfigureAwait(false);
            _current = updated;
        }
        finally
        {
            _currentLock.Release();
        }

        if (!notify)
            return;

        // Skip the notification entirely when no binding's matched expression/scope/validity
        // actually changed (e.g. a method-body or comment edit). Publishing here drives
        // feature-file reparsing downstream (BindingRegistryChangedHandler) and .cs
        // binding-validation diagnostics (CSharpDiagnosticsRegistryChangedHandler),
        // both of which can only produce a different result when a step definition's expression,
        // a hook's scope/order, or any binding's Error was added, removed, or edited -- so
        // there's nothing for either pipeline to do otherwise, and running them anyway would just
        // burn CPU on every keystroke. Both checks are needed: a hook-only edit (e.g. adding
        // [BeforeScenario]) doesn't touch any step definition, so relying on HasExpressionChanges
        // alone leaves the hook-count CodeLens stale until the next full rebuild. Error is included in both checks' own comparison (see their remarks) rather
        // than added as a third check here, since a binding can carry an Error independent of
        // whether it's a step definition or a hook.
        if (!ProjectBindingRegistry.HasExpressionChanges(previous, updated, file.FullName)
            && !ProjectBindingRegistry.HasHookChanges(previous, updated, file.FullName))
            return;

        _bindingRegistryChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Announces the source-level updates applied with <c>notify: false</c>, as one patch. For a
    /// caller that updates several files and wants the project reconciled once.
    /// </summary>
    public void NotifyPatched() => _bindingRegistryChanged?.Invoke(this, false);

    // ── Source-level fallback ────────────────────────────────────────────────

    /// <summary>What one source-level fallback pass added to the registry.</summary>
    private readonly record struct SourceFallbackResult(int AddedStepDefinitions, int AddedHooks, int ParsedFileCount)
    {
        public bool AddedAny => AddedStepDefinitions > 0 || AddedHooks > 0;
    }

    /// <summary>
    /// Fills the registry from source after a connector run that produced no bindings
    /// (<paramref name="status"/> is <see cref="ConnectorDiscoveryStatus.Failed"/> or
    /// <see cref="ConnectorDiscoveryStatus.Skipped"/>): every project binding file the registry
    /// has no bindings for yet is parsed with Roslyn and patched in. Files that already have
    /// bindings -- from the last good connector run, or from an earlier source-level patch -- are
    /// left alone. When anything was added, <see cref="BindingRegistryChanged"/> is raised as a full
    /// replacement so every feature file of the project is matched against the new bindings.
    /// </summary>
    private async Task<SourceFallbackResult> ApplySourceFallbackAsync(ConnectorDiscoveryStatus status, CancellationToken ct)
    {
        if (_sourceFileProvider is null)
            return default;

        IReadOnlyList<CsFileToReconcile> files;
        try
        {
            files = _sourceFileProvider.GetBindingSourceFiles(_project);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                $"[{_project.ProjectName}] Could not list binding source files for source-level discovery: {ex.Message}");
            return default;
        }

        var before = _current;
        var uncovered = files.Where(f => !before.HasAnyBindingFor(f.FilePath)).ToList();
        if (uncovered.Count == 0)
            return default;

        foreach (var file in uncovered)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // notify: false -- one full-replacement notification is raised below for the
                // whole batch instead of one per file.
                await ApplyRoslynFileUpdateAsync(
                        FileDetails.FromPath(file.FilePath).WithCSharpContent(file.Text), notify: false)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    $"[{_project.ProjectName}] Source-level discovery failed for '{file.FilePath}': {ex.Message}");
            }
        }

        ct.ThrowIfCancellationRequested();

        var after = _current;
        var result = new SourceFallbackResult(
            after.StepDefinitions.Length - before.StepDefinitions.Length,
            after.Hooks.Length - before.Hooks.Length,
            uncovered.Count);
        if (!result.AddedAny)
            return result;

        var reason = status == ConnectorDiscoveryStatus.Failed
            ? "Binding discovery from the compiled assembly failed (see the warnings above)"
            : "The project has not been built yet";
        _logger.LogWarning(
            $"[{_project.ProjectName}] {reason}; using {result.AddedStepDefinitions} step definition(s) and " +
            $"{result.AddedHooks} hook(s) discovered from {result.ParsedFileCount} source file(s) instead. Bindings " +
            "declared in referenced assemblies are not available until discovery from the compiled " +
            "assembly succeeds.");

        _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, new()
        {
            ["DiscoverySource"] = "Roslyn",
            ["TriggerContext"] = "connectorFallback",
            ["IsFailed"] = false,
            ["ConnectorStatus"] = status.ToString(),
            ["ProjectTargetFramework"] = _project.TargetFrameworkMonikers,
            [TelemetryProperties.StepDefinitionCount] = after.StepDefinitions.Length,
            [TelemetryProperties.HookCount] = after.Hooks.Length,
        });

        _bindingRegistryChanged?.Invoke(this, true);
        return result;
    }

    /// <summary>
    /// Tells the user, in the IDE's Reqnroll output pane, that discovery from the compiled assembly
    /// failed and which bindings the project has instead, so a step shown as undefined has a visible
    /// explanation without opening the server log.
    /// </summary>
    internal static string FormatConnectorFailureMessage(
        string projectName, string? failureReason, int addedStepDefinitions, int addedHooks,
        ProjectBindingRegistry current)
    {
        var reason = string.IsNullOrWhiteSpace(failureReason) ? "." : $": {failureReason!.Trim()}";
        var message = $"[{projectName}] Binding discovery from the compiled assembly failed{reason}";

        string outcome;
        if (addedStepDefinitions > 0 || addedHooks > 0)
            outcome =
                $"Using {addedStepDefinitions} step definition(s) and {addedHooks} hook(s) found in the " +
                "project's source files instead. Bindings declared in referenced assemblies are not " +
                "available until discovery from the compiled assembly succeeds.";
        else if (!ReferenceEquals(current, ProjectBindingRegistry.Invalid) && (current.StepDefinitions.Length > 0 || current.Hooks.Length > 0))
            outcome =
                $"Keeping the {current.StepDefinitions.Length} step definition(s) and {current.Hooks.Length} " +
                "hook(s) found earlier.";
        else
            outcome = "No bindings were found in the project's source files either.";

        return $"{message}{Environment.NewLine}{outcome} The language server log has the details.";
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    /// <summary>Cancels and disposes the provider's background discovery loop.</summary>
    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_cts_lock)
        {
            cts  = _cts;
            _cts = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        _currentLock.Dispose();
    }

    /// <summary>
    /// The current discovery inputs, or null when the output assembly does not exist (or the inputs
    /// cannot be read), in which case nothing is deduplicated.
    /// </summary>
    private string? TryGetInputStamp()
    {
        try
        {
            var path = _project.OutputAssemblyPath;
            if (string.IsNullOrEmpty(path) || !_fileSystem.File.Exists(path))
                return null;
            return ConnectorDiscoveryService.ComputeHash(_fileSystem, _project);
        }
        catch
        {
            return null;
        }
    }

    // Marks the run owning ct as finished so the next trigger for the same inputs may start one
    // (e.g. after a failed run). A superseded run must not clear its successor's stamp.
    private void ClearInFlight(CancellationToken ct)
    {
        lock (_cts_lock)
        {
            if (_inFlightToken == ct)
                _inFlightStamp = null;
        }
    }

    // ── Discovery loop ────────────────────────────────────────────────────────

    private async Task RunDiscoveryAsync(CancellationToken ct)
    {
        try
        {
            await RunDiscoveryCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ClearInFlight(ct);
        }
    }

    private async Task RunDiscoveryCoreAsync(CancellationToken ct)
    {
        // Times only the discovery run itself (not the debounce); declared outside the try so the
        // failure event can report it too.
        var stopwatch = new System.Diagnostics.Stopwatch();
        try
        {
            // Debounce: absorb file-system churn from incremental builds.
            await Task.Delay(DebounceMilliseconds, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            stopwatch.Start();
            var outcome = await Task
                .Run(() => _discoveryService.RunDiscovery(_project, _current, _lastHash, ct), ct)
                .ConfigureAwait(false);
            stopwatch.Stop();

            ct.ThrowIfCancellationRequested();

            // The connector has finished: from here the run's outcome (a swapped registry and
            // advanced hash, or a hash match) answers any further trigger for these inputs, so it
            // is no longer "in flight" -- and clearing it before the registry-changed event below
            // means a trigger raised in response to that event is never mistaken for a duplicate.
            // The Discovered case clears again after committing, so a trigger can't slip in between
            // here and the _lastHash write and re-run against a stale hash.
            if (outcome.Status != ConnectorDiscoveryStatus.Discovered)
                ClearInFlight(ct);

            // Every non-Discovered status hands back the unchanged last-good registry and
            // hash, so the hash cannot tell these apart -- the status does. None of them swaps the
            // registry or advances _lastHash, so the next trigger retries exactly as before.
            switch (outcome.Status)
            {
                case ConnectorDiscoveryStatus.NotReqnrollProject:
                    // Nothing ran and no bindings are expected: no outcome to report, no fallback.
                    return;

                case ConnectorDiscoveryStatus.Skipped:
                    // No assembly yet: nothing ran, so there is no discovery outcome to report, and
                    // the first real run is still the project load. Bindings can still come from
                    // source.
                    await ApplySourceFallbackAsync(outcome.Status, ct).ConfigureAwait(false);
                    return;

                case ConnectorDiscoveryStatus.Failed:
                    // The connector threw or reported failure (already logged by the service). Same
                    // shape as the unexpected-exception event below, minus the raw error text: the
                    // connector's own error is deliberately not forwarded, only its
                    // whitelisted telemetry. _isFirstRun is kept for the same reason as there.
                    var failureProperties = new Dictionary<string, object?>
                    {
                        ["DiscoverySource"] = "Connector",
                        ["TriggerContext"] = _isFirstRun ? "projectLoad" : "build",
                        ["IsFailed"] = true,
                        ["ProjectTargetFramework"] = _project.TargetFrameworkMonikers,
                        ["DurationMs"] = (long)stopwatch.Elapsed.TotalMilliseconds,
                        ["DurationBucket"] = OperationDurationRecorder.Bucket(stopwatch.Elapsed.TotalMilliseconds),
                    };
                    _discoveryService.LastRunTelemetry?.AddTo(failureProperties);
                    _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, failureProperties);

                    var fallback = await ApplySourceFallbackAsync(outcome.Status, ct).ConfigureAwait(false);
                    _clientOutputLog?.Warning(FormatConnectorFailureMessage(
                        _project.ProjectName, outcome.FailureReason, fallback.AddedStepDefinitions,
                        fallback.AddedHooks, _current));
                    return;
            }

            var (newRegistry, newHash) = outcome;

            // Skip the swap if nothing changed (unchanged inputs; RunDiscovery returned lastGood).
            if (outcome.Status == ConnectorDiscoveryStatus.Unchanged)
            {
                // Lightweight telemetry: connector hash-noop rate (membership index / telemetry
                // design §4.2).
                _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, new()
                {
                    ["DiscoverySource"] = "Connector",
                    ["HashMatched"] = true,
                    ["TriggerContext"] = _isFirstRun ? "projectLoad" : "build",
                    ["IsFailed"] = false,
                    ["ProjectTargetFramework"] = _project.TargetFrameworkMonikers,
                    ["DurationMs"] = (long)stopwatch.Elapsed.TotalMilliseconds,
                    ["DurationBucket"] = OperationDurationRecorder.Bucket(stopwatch.Elapsed.TotalMilliseconds),
                });
                if (_isFirstRun) _isFirstRun = false;
                return;
            }

            // The registry and its hash are committed together after the wait: a run cancelled while
            // waiting for the lock leaves both untouched, so the run that superseded it still sees a
            // hash mismatch and swaps in the new registry instead of taking the hash-match no-op.
            await _currentLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _lastHash = newHash;
                _current = newRegistry;
            }
            finally
            {
                _currentLock.Release();
            }

            ClearInFlight(ct);

            // Only reachable on a Discovered outcome, i.e. when RunDiscovery actually found and read
            // a compiled DLL (an unset OutputAssemblyPath or a not-yet-built file is Skipped, so this
            // branch can't be reached by an unbuilt project). See HasSuccessfulConnectorRun's remarks.
            _hasSuccessfulConnectorRun = true;

            // Telemetry: connector discovery event (membership index / telemetry design §2.2).
            var triggerContext = _isFirstRun ? "projectLoad" : "build";
            _isFirstRun = false;
            // StepArgumentTransformations are not reported: the connector surfaces them, but
            // ProjectBindingRegistry does not model them, so there is no count to emit here.
            var properties = new Dictionary<string, object?>
            {
                ["DiscoverySource"] = "Connector",
                ["TriggerContext"] = triggerContext,
                ["IsFailed"] = false,
                ["StepDefinitionCount"] = newRegistry.StepDefinitions.Length,
                ["HookCount"] = newRegistry.Hooks.Length,
                ["ProjectTargetFramework"] = _project.TargetFrameworkMonikers,
                ["DurationMs"] = (long)stopwatch.Elapsed.TotalMilliseconds,
                ["DurationBucket"] = OperationDurationRecorder.Bucket(stopwatch.Elapsed.TotalMilliseconds),
            };
            // Project profile (Reqnroll version, legacy SpecFlow, connector type, exit
            // code) from the connector run, whitelisted by ConnectorRunTelemetry -- never the
            // connector's command line or raw error text.
            _discoveryService.LastRunTelemetry?.AddTo(properties);
            _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, properties);

            _bindingRegistryChanged?.Invoke(this, true);

            // The project snapshot, a separate event so the discovery
            // event's schema stays stable. Same trigger point, so it re-sends on every build that
            // changed the bindings; the hash-noop path above sends none because nothing changed.
            // Sent after the registry-changed notification so telemetry can never delay consumers
            // of the new bindings. FeatureFileCount comes from the link-aware membership index (an
            // in-memory query, no folder walk) and is omitted until the baseline has arrived.
            // Guarded: the registry already changed successfully, so a fault while building this
            // snapshot must not fall into the catch below and be reported as a failed discovery.
            try
            {
                _telemetryService?.SendEvent(
                    TelemetryEvents.ProjectCharacteristicsReported,
                    ProjectCharacteristicsTelemetry.Build(
                        newRegistry, _featureFileLookup?.CountFeatureFiles(_project), _project.TargetFrameworkMonikers,
                        _project.PackageReferences));
            }
            catch (Exception ex)
            {
                _logger.LogVerbose($"[{_project.ProjectName}] ProjectCharacteristics telemetry failed: {ex.Message}");
            }
        }
        catch (OperationCanceledException)
        {
            // Normal: a newer TriggerRefresh cancelled this run. Not a failure — no telemetry.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                $"[{_project.ProjectName}] Unexpected error during binding discovery: {ex.Message}");

            // Telemetry: connector discovery failure (membership index / telemetry design §2.2
            // IsFailed / §4.3 error recovery).
            // _isFirstRun is intentionally NOT cleared here: a failed initial load is still a load,
            // so a subsequent (hopefully successful) run continues to report "projectLoad".
            _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, new()
            {
                ["DiscoverySource"] = "Connector",
                ["TriggerContext"] = _isFirstRun ? "projectLoad" : "build",
                ["IsFailed"] = true,
                ["ErrorMessage"] = ex.Message,
                ["ProjectTargetFramework"] = _project.TargetFrameworkMonikers,
                ["DurationMs"] = (long)stopwatch.Elapsed.TotalMilliseconds,
                ["DurationBucket"] = OperationDurationRecorder.Bucket(stopwatch.Elapsed.TotalMilliseconds),
            });
        }
    }
}
