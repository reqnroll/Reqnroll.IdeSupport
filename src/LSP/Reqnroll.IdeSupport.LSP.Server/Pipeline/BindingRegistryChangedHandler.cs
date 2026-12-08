using System.Diagnostics;
using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Handles the binding-registry-change events and membership deltas: keeps the registry consistent
/// (Roslyn rediscovery after a replacement; discovering added and purging removed binding files after
/// a delta), then has
/// <see cref="IProjectFeatureFileReconciler"/> re-derive the affected project's feature files.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Handle(BindingRegistryReplacedNotification, CancellationToken)"/> (full connector
/// run) and <see cref="Handle(ProjectMembershipBaselineReceivedNotification, CancellationToken)"/>
/// (the project's membership is now known): all feature files owned by the project are scanned inline — including files not currently open in the editor — so that the binding
/// match cache is workspace-complete for Find Step Definition Usages / Find All References. The
/// file list is obtained from the membership index (I1) when a baseline has been received;
/// otherwise it falls back to a folder glob for backwards compatibility with clients that do not
/// send <c>reqnroll/projectFiles</c>.
/// </para>
/// <para>
/// <see cref="Handle(BindingRegistryPatchedNotification, CancellationToken)"/> (incremental
/// Roslyn per-file patch on a <c>.cs</c> edit): only the currently open feature files owned by the
/// project are re-parsed immediately; closed files are rescanned after a debounce.
/// </para>
/// <para>
/// <see cref="Handle(ProjectMembershipDeltaAppliedNotification, CancellationToken)"/>: discovers the
/// bindings of binding files the delta added and purges those of the files it removed, then reconciles
/// the project's feature files the same way as a patch. All steps run in this one handler, so the
/// registry is always up to date before the reparse.
/// </para>
/// </remarks>
public class BindingRegistryChangedHandler :
    INotificationHandler<BindingRegistryReplacedNotification>,
    INotificationHandler<ProjectMembershipBaselineReceivedNotification>,
    INotificationHandler<BindingRegistryPatchedNotification>,
    INotificationHandler<ProjectMembershipDeltaAppliedNotification>
{
    private readonly ILanguageServerFacade          _languageServer;
    private readonly ClientIdeContext               _clientIde;
    private readonly ICSharpBindingDiscoveryService _csharpDiscoveryService;
    private readonly IProjectFeatureFileReconciler  _featureFileReconciler;
    private readonly IIdeSupportLogger              _logger;
    private readonly IOperationDurationRecorder     _recorder;
    private readonly CsFileReconciliationSelector   _csFileSelector;
    private readonly ICSharpFileTextCache           _csharpFileTextCache;
    private readonly ICSharpDiagnosticsPublisher    _diagnosticsPublisher;

    /// <summary>Initializes a new instance of the <see cref="BindingRegistryChangedHandler"/> class.</summary>
    public BindingRegistryChangedHandler(
        ICSharpFileTextCache csharpFileTextCache,
        ILspWorkspaceScopeManager scopeManager,
        ILanguageServerFacade languageServer,
        ClientIdeContext clientIde,
        ICSharpBindingDiscoveryService csharpDiscoveryService,
        IProjectFeatureFileReconciler featureFileReconciler,
        IIdeSupportLogger logger,
        IFileSystemForIDE fileSystem,
        ICSharpDiagnosticsPublisher diagnosticsPublisher,
        IOperationDurationRecorder? recorder = null)
    {
        _csharpFileTextCache    = csharpFileTextCache;
        _diagnosticsPublisher   = diagnosticsPublisher;
        _languageServer         = languageServer;
        _clientIde              = clientIde;
        _csharpDiscoveryService = csharpDiscoveryService;
        _featureFileReconciler  = featureFileReconciler;
        _logger                 = logger;
        _recorder               = recorder ?? NullOperationDurationRecorder.Instance;
        _csFileSelector         = new CsFileReconciliationSelector(scopeManager, csharpFileTextCache, fileSystem, logger);
    }

    /// <summary>
    /// Handles a full registry replacement: re-runs Roslyn source-level discovery to refresh
    /// bindings from open/edited <c>.cs</c> files that may not be reflected in the just-loaded
    /// compiled DLL, scans every closed feature file in the project, reparses every open one, and
    /// asks the client to refresh its code lens.
    /// </summary>
    public Task Handle(
        BindingRegistryReplacedNotification notification,
        CancellationToken cancellationToken)
        => ReconcileProjectFullyAsync(notification.Project, cancellationToken);

    /// <summary>
    /// Handles a project's membership baseline the same way as a full replacement. Roslyn rediscovery
    /// picks up <c>.cs</c> buffers that were synced while the project had no known owner, and the
    /// closed-file scan now reads the membership index instead of a folder glob.
    /// </summary>
    public Task Handle(
        ProjectMembershipBaselineReceivedNotification notification,
        CancellationToken cancellationToken)
        => ReconcileProjectFullyAsync(notification.Project, cancellationToken);

    private async Task ReconcileProjectFullyAsync(LspReqnrollProject project, CancellationToken cancellationToken)
    {
        // Performance Verification (Layer 4): time the binding-registry reconciliation —
        // the pipeline behind several cross-project binding-ownership bugs.
        // Manual Stopwatch (not Measure's using-scope) because the file/step counts below — the
        // PERF-line "what grew" tag — are only known once the scan/reparse calls
        // return, not at the top of this method.
        var startTimestamp = Stopwatch.GetTimestamp();
        var scannedFileCount = 0;
        var reparsedFileCount = 0;
        try
        {
            // The Connector provides bindings from the compiled DLL, which may be stale if the
            // user renamed/edited bindings without rebuilding. Source-level discovery replaces
            // the stale compiled entries with fresh source-level data, preventing "Step
            // definition not found" (and the inverse, a step still shown as bound to a renamed
            // binding) on files edited but not rebuilt.
            await RediscoverCsFilesAsync(project, cancellationToken)
                .ConfigureAwait(false);

            (scannedFileCount, reparsedFileCount) = await _featureFileReconciler
                .ReconcileFullyAsync(project, cancellationToken)
                .ConfigureAwait(false);

            // VS package auto-load / startup race avoidance, piece 2b: after the binding registry
            // is populated (Connector run complete), ask the client to refresh its code lens.
            // Without this, a .cs file that was the
            // foreground editor at startup keeps the (count-less) code lenses it rendered before the
            // server was ready, until the user navigates away and back to re-realize the view.
            await CodeLensRefreshRequester.RequestRefreshAsync(
                    _languageServer, _clientIde, _logger, project.ProjectName,
                    isFullReplacement: true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _recorder.Record(
                InternalLspMethodNames.InternalBindingRegistryReconcile,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                detail: $"scannedFiles={scannedFileCount} reparsedFiles={reparsedFileCount}");
        }
    }

    /// <summary>
    /// Handles an incremental registry patch: schedules a debounced closed-file rescan (a burst of
    /// edits collapses into one rescan after they settle) and reparses every currently open
    /// feature file owned by the project immediately.
    /// </summary>
    public Task Handle(
        BindingRegistryPatchedNotification notification,
        CancellationToken cancellationToken)
        => _featureFileReconciler.ReconcileIncrementallyAsync(notification.Project, cancellationToken);

    /// <summary>
    /// Handles an applied membership delta: discovers the bindings of the binding files it added and
    /// purges those of the files it removed, then reconciles the project's feature files as for a
    /// patch, which it does even without binding changes because the delta may have re-attributed an
    /// already-open buffer to this project. Projects that consume the added or removed files' bindings
    /// are updated and reconciled the same way.
    /// </summary>
    /// <remarks>
    /// Each affected project is reconciled exactly once per delta, however many files it names:
    /// neither discovery nor the purge raises a registry-change event of its own. Visual Studio never
    /// sends <c>workspace/didChangeWatchedFiles</c> for a deleted binding file, so this is the removal
    /// path VS relies on; <see cref="WatchedFilesHandler"/>'s deletion path covers the other clients.
    /// </remarks>
    public async Task Handle(
        ProjectMembershipDeltaAppliedNotification notification,
        CancellationToken cancellationToken)
    {
        var consumers = await ApplyBindingFileChangesAsync(notification, cancellationToken).ConfigureAwait(false);

        await _featureFileReconciler.ReconcileIncrementallyAsync(notification.Project, cancellationToken)
            .ConfigureAwait(false);

        foreach (var consumer in consumers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _featureFileReconciler.ReconcileIncrementallyAsync(consumer, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Brings the registries up to date with the binding files a membership delta added and removed,
    /// and returns the consuming projects that were updated, each once. Added files go first: the
    /// removed files' bindings are among the evidence of who consumes the project, so they must
    /// still be there then.
    /// </summary>
    private async Task<IReadOnlyList<LspReqnrollProject>> ApplyBindingFileChangesAsync(
        ProjectMembershipDeltaAppliedNotification notification,
        CancellationToken cancellationToken)
    {
        var added   = notification.AddedBindingPaths;
        var removed = notification.RemovedBindingPaths;
        if (added.Count == 0 && removed.Count == 0)
            return [];

        var consumers = new HashSet<LspReqnrollProject>();
        var startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            if (added.Count > 0)
            {
                consumers.UnionWith(await _csharpDiscoveryService
                    .AddFilesToProjectAsync(notification.Project, added, removed, cancellationToken)
                    .ConfigureAwait(false));

                PublishDiagnosticsForOpenFiles(added);
            }

            if (removed.Count > 0)
            {
                consumers.UnionWith(await _csharpDiscoveryService
                    .RemoveFilesFromProjectAsync(notification.Project, removed, cancellationToken)
                    .ConfigureAwait(false));
            }
        }
        finally
        {
            _recorder.Record(
                InternalLspMethodNames.InternalBindingRegistryReconcile,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                detail: $"addedFiles={added.Count} removedFiles={removed.Count} consumers={consumers.Count}");
        }

        return consumers.ToList();
    }

    // An added file can already be open (a rename opens the new name before the delta arrives). Its
    // diagnostics come from its own bindings, which are only now discovered, and no registry-change
    // event is raised that would publish them.
    private void PublishDiagnosticsForOpenFiles(IReadOnlyCollection<string> filePaths)
    {
        var files = filePaths.Select(FileKey.FromPath).ToHashSet();
        foreach (var entry in _csharpFileTextCache.All)
        {
            if (files.Contains(FileKey.FromPath(entry.Uri.GetFileSystemPath())))
                _diagnosticsPublisher.Publish(entry.Uri, version: null);
        }
    }

    /// <summary>
    /// After a full registry replacement (which loads bindings from the compiled assembly),
    /// re-runs Roslyn source-level discovery on the <c>.cs</c> files <see cref="CsFileReconciliationSelector"/>
    /// selects, so that source edited <em>since the last build</em> overrides the stale compiled
    /// bindings. Files unchanged since the build are faithfully represented by the DLL and are
    /// skipped to bound the cost (selection policy lives in the selector, this method
    /// owns only the reconciliation call and its notify-suppression/error-handling per file).
    /// Reconciliation is delegated to <see cref="ICSharpBindingDiscoveryService"/>, which patches
    /// the project's registry directly without consulting the membership index (the baseline may
    /// not have arrived yet at startup).
    /// </summary>
    private async Task RediscoverCsFilesAsync(LspReqnrollProject project, CancellationToken ct)
    {
        var filesToReconcile = _csFileSelector.Collect(project);
        if (filesToReconcile.Count == 0)
            return;

        _logger.LogInfo(
            $"[Connector startup] Roslyn-reconciling {filesToReconcile.Count} .cs file(s) for project " +
            $"'{project.ProjectName}' to override potentially stale compiled bindings.");

        foreach (var file in filesToReconcile)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // notify: false -- this method's own caller already reparses every open feature
                // file and publishes MatchCacheChangedNotification unconditionally right after
                // RediscoverCsFilesAsync returns. Without this, the notification
                // ApplyRoslynFileUpdateAsync raises when its Roslyn-parsed result differs at all
                // from the connector's just-loaded reflection-based extraction -- which it
                // essentially always does, real edit or not -- fired a second, fully independent
                // registry-change notification that redundantly reparsed the same feature files
                // again moments later.
                await _csharpDiscoveryService
                    .UpdateFromSourceForProjectAsync(project, file.FilePath, file.Text, ct, notify: false)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    $"[Connector startup] Roslyn rediscovery failed for '{file.FilePath}': {ex.Message}");
            }
        }
    }
}
