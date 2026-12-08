using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json;
using NuGet.VisualStudio;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.ProjectSystem.Settings;
using Reqnroll.IdeSupport.VisualStudio;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspInterception;
using Reqnroll.IdeSupport.VisualStudio.IdeServices;
using Reqnroll.IdeSupport.VisualStudio.Utilities;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>
/// Monitors DTE solution and build events, and per-item add/remove/rename events via
/// <see cref="IVsTrackProjectDocumentsEvents2"/>, and sends <c>reqnroll/projectLoaded</c>,
/// <c>reqnroll/projectUnloaded</c>, and <c>reqnroll/projectFiles</c> notifications to the
/// LSP server via <see cref="LspInterceptingPipe"/>.
/// </summary>
/// <remarks>
/// Created by <see cref="ReqnrollLanguageClient"/> after the server has initialised
/// successfully.  Holds strong references to DTE event sinks — required because DTE
/// event objects are COM and are released if only a weak reference is held.
///
/// Solution Explorer renames/adds/removes of a single feature or binding file do not raise
/// any <see cref="SolutionEvents"/> or <see cref="BuildEvents"/> — those only cover whole
/// projects and full builds. Without <see cref="IVsTrackProjectDocumentsEvents2"/>, a rename
/// left the server's file-membership index (<c>reqnroll/projectFiles</c>) pointing at the old
/// path until the next full build or solution reload, so the renamed file appeared unowned
/// (no diagnostics, no step rename) in the meantime.
///
/// Folder operations raise only the directory events, not per-file events for the files inside,
/// so those re-send the affected projects' full baseline instead of a delta.
///
/// A file deleted outside Visual Studio (a branch switch, <c>git rm</c>) raises none of these events.
/// <see cref="ProjectMemberFileWatcher"/> watches the member files of every baseline and delta sent
/// here, and its findings go out as <c>reqnroll/projectFiles</c> deltas. A removal that both it and
/// Visual Studio report is harmless: the server ignores a file it no longer knows.
///
/// Visual Studio never sends <c>workspace/didChangeWatchedFiles</c> either, so this class sends that
/// notification for what the same watcher finds changed: the content of feature and C# member files, and each
/// project's configuration files (<c>reqnroll.json</c> and its siblings).
/// </remarks>
internal sealed class VsProjectEventMonitor : IDisposable, IVsTrackProjectDocumentsEvents2
{
    private readonly LspInterceptingPipe    _pipe;
    private readonly ILogger<VsProjectEventMonitor> _logger;
    private readonly DTE2                   _dte;
    private readonly IServiceProvider       _serviceProvider;
    private readonly DocumentActivationState _activationState;

    // DTE event sinks — must be kept alive as fields.
    private readonly SolutionEvents _solutionEvents;
    private readonly BuildEvents    _buildEvents;
    private readonly WindowEvents   _windowEvents;

    // Item-level tracking (add/remove/rename of individual files) via the shell service —
    // DTE has no project-agnostic equivalent of these events.
    private readonly IVsTrackProjectDocuments2? _trackProjectDocuments;
    private uint _trackProjectDocumentsCookie;

    private bool _disposed;
    private readonly CancellationTokenSource _cts = new();

    // How long the watched files must be left alone before what changed on disk is reported.
    private static readonly TimeSpan FileQuietPeriod = TimeSpan.FromSeconds(1);

    // Notices member files deleted or changed outside Visual Studio, and configuration file changes.
    private readonly ProjectMemberFileWatcher _memberFiles;

    // Resolved lazily (not in the constructor) since MEF composition may not be ready yet at
    // construction time; cached thereafter. Used only for evicting its cached project scopes on
    // project removal/solution close — every other responsibility in this class talks to DTE/the LSP pipe directly.
    private IVsIdeScope? _ideScope;

    // Subscribed lazily, on first need (a projectLoaded baseline that went out with
    // NuGet reporting ProjectNotReady), not in the constructor — most sessions never hit that path
    // (NuGet is already ready by the time the solution finishes loading), so there is no reason to
    // pay for MEF resolution and an event subscription that will never fire. Once subscribed, it
    // stays subscribed for the object's lifetime; there is no unsubscribe-when-no-longer-needed,
    // since a later project add/reload could hit ProjectNotReady again just as easily.
    private IVsNuGetProjectUpdateEvents? _nugetProjectUpdateEvents;
    private bool _nugetRestoreResendSubscriptionAttempted;

    /// <summary>
    /// Subscribes to DTE solution/build/window events and, if available,
    /// <see cref="IVsTrackProjectDocumentsEvents2"/>. Must be called on the UI thread.
    /// </summary>
    public VsProjectEventMonitor(
        LspInterceptingPipe pipe,
        ILogger<VsProjectEventMonitor> logger,
        IServiceProvider serviceProvider,
        DocumentActivationState activationState)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _pipe            = pipe            ?? throw new ArgumentNullException(nameof(pipe));
        _logger          = logger          ?? throw new ArgumentNullException(nameof(logger));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _activationState = activationState ?? throw new ArgumentNullException(nameof(activationState));

        _dte = (DTE2)serviceProvider.GetService(typeof(DTE))
               ?? throw new InvalidOperationException("DTE service not available.");

        _memberFiles = new ProjectMemberFileWatcher(
            new PhysicalMemberFileSystem(),
            elapsed => new QuietPeriodTimer(FileQuietPeriod, elapsed),
            ReportDiskChanges,
            logger);

        _solutionEvents = _dte.Events.SolutionEvents;
        _buildEvents    = _dte.Events.BuildEvents;
        _windowEvents   = _dte.Events.WindowEvents;

        _solutionEvents.ProjectAdded   += OnProjectAdded;
        _solutionEvents.ProjectRemoved += OnProjectRemoved;
        _solutionEvents.Opened         += OnSolutionOpened;
        _solutionEvents.AfterClosing   += OnSolutionClosed;
        _buildEvents.OnBuildDone       += OnBuildDone;
        _windowEvents.WindowActivated  += OnWindowActivated;

        _trackProjectDocuments = serviceProvider.GetService(typeof(SVsTrackProjectDocuments))
            as IVsTrackProjectDocuments2;
        if (_trackProjectDocuments is not null &&
            ErrorHandler.Succeeded(_trackProjectDocuments.AdviseTrackProjectDocumentsEvents(
                this, out _trackProjectDocumentsCookie)))
        {
            _logger.LogDebug("VsProjectEventMonitor: subscribed to IVsTrackProjectDocumentsEvents2.");
        }
        else
        {
            _logger.LogWarning(
                "VsProjectEventMonitor: could not subscribe to IVsTrackProjectDocumentsEvents2; " +
                "per-file add/remove/rename will not be reflected until the next build or solution reload.");
            _trackProjectDocuments = null;
        }
    }

    // ── Initial flush ─────────────────────────────────────────────────────────

    /// <summary>
    /// Sends <c>reqnroll/projectLoaded</c> and <c>reqnroll/projectFiles</c> for every project
    /// currently in the solution.  Call once immediately after the server has initialised.
    /// </summary>
    public async Task SendInitialProjectsAsync(CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

        var solution = _dte.Solution;
        if (solution?.IsOpen != true)
            return;

        // Materialised before the first await: the enumeration walks DTE on the UI thread, and the
        // awaits below can resume elsewhere.
        var projects = VsUtils.GetAllProjects(solution).ToList();

        foreach (var project in projects)
        {
            await TrySendProjectLoadedAsync(project, ct).ConfigureAwait(false);
            await TrySendProjectFilesAsync(project, ct).ConfigureAwait(false);
        }
    }

    // ── Scaffold notification ─────────────────────────────────────────────────

    /// <summary>
    /// Sends a <c>reqnroll/projectFiles</c> delta that registers a newly scaffolded
    /// <c>.cs</c> file in the server's membership index so Roslyn discovery accepts it.
    /// Must be called BEFORE the server receives <c>textDocument/didOpen</c> for the file.
    /// </summary>
    public async Task SendScaffoldedFileAsync(string filePath, CancellationToken ct)
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            var project = FindProjectContaining(filePath);
            if (project is null)
            {
                _logger.LogWarning(
                    "VsProjectEventMonitor: no project found for scaffolded file {FilePath}", filePath);
                return;
            }

            var projectFile = project.FullName;
            var tfm = VsUtils.GetTargetFrameworkMoniker(project) ?? string.Empty;
            var entries = new[] { new ProjectFileDelta(filePath, Role: 1, Added: true) };
            // Only a file that is on disk already is watched: one still to be written would be reported
            // as deleted. Visual Studio's own add event, or the next baseline, picks it up later.
            if (File.Exists(filePath))
                TrackMemberFiles(() => _memberFiles.ApplyDelta(projectFile, entries));
            var paramsJson = VsProjectPayloadBuilder.SerializeProjectFilesDelta(projectFile, tfm, entries);
            await _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollProjectFiles, paramsJson, ct)
                       .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent projectFiles delta for scaffolded file {FileName} in {ProjectName}",
                Path.GetFileName(filePath), project.Name);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "VsProjectEventMonitor: SendScaffoldedFileAsync failed for {FilePath}", filePath);
        }
    }

    // ── Document activation notification ──────────────────────────

    /// <summary>
    /// Sends <c>reqnroll/documentActivated</c> for a <c>.feature</c> file the user just switched
    /// to, so the server recomputes and republishes diagnostics/semantic tokens for it
    /// independent of whatever originally left it stale.
    /// </summary>
    public Task SendDocumentActivatedAsync(string filePath, CancellationToken ct)
    {
        var featureUri = new Uri(filePath).AbsoluteUri;
        var paramsObj = new { uri = featureUri };
        var paramsJson = JsonConvert.SerializeObject(paramsObj, Formatting.None);

        _logger.LogDebug(
            "VsProjectEventMonitor: sending documentActivated for {FileName}", Path.GetFileName(filePath));

        return _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollDocumentActivated, paramsJson, ct);
    }

    private Project? FindProjectContaining(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var solution = _dte.Solution;
        if (solution?.IsOpen != true)
            return null;

        Project? best    = null;
        int      bestLen = 0;
        foreach (var project in VsUtils.GetAllProjects(solution))
        {
            var folder = Path.GetDirectoryName(project.FullName) ?? string.Empty;
            if (PathUtils.IsUnderFolder(filePath, folder) &&
                folder.Length > bestLen)
            {
                best    = project;
                bestLen = folder.Length;
            }
        }
        return best;
    }

    // ── DTE event handlers ────────────────────────────────────────────────────

    private void OnProjectAdded(Project project)
        => FireAndForget(async ct =>
        {
            await TrySendProjectLoadedAsync(project, ct).ConfigureAwait(false);
            await TrySendProjectFilesAsync(project, ct).ConfigureAwait(false);
        });

    private void OnProjectRemoved(Project project)
    {
        ThreadHelper.ThrowIfNotOnUIThread(); // DTE raises SolutionEvents on the UI thread.
        // Evicted synchronously, while DTE still guarantees the removed Project is readable — the
        // notification below is deferred and only reads it after a thread hop.
        RemoveCachedProjectScopes(ideScope => ideScope.RemoveProjectScope(project));
        TrackMemberFiles(() =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _memberFiles.RemoveProject(project.FullName);
        });
        FireAndForget(ct => TrySendProjectUnloadedAsync(project, ct));
    }

    private void OnSolutionOpened()
        => FireAndForget(ct => SendInitialProjectsAsync(ct));

    private void OnSolutionClosed()
    {
        ThreadHelper.ThrowIfNotOnUIThread(); // DTE raises SolutionEvents on the UI thread.
        // The server needs nothing more — projects are removed individually via OnProjectRemoved
        // before this fires. Sweep the IDE scope's project-scope cache anyway, so a scope cached under
        // a path no removal named (e.g. a renamed project's old path) does not outlive the solution.
        RemoveCachedProjectScopes(ideScope => ideScope.RemoveAllProjectScopes());
        TrackMemberFiles(_memberFiles.Clear);
    }

    /// <summary>
    /// Best-effort eviction of <see cref="VsIdeScope"/>'s cached project scopes, so a project that is
    /// unloaded/removed and later reloaded under the same path gets a fresh scope instead of one still
    /// holding the old DTE <see cref="Project"/>. Never allowed to break the event.
    /// </summary>
    private void RemoveCachedProjectScopes(Action<VsIdeScope> remove)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            _ideScope ??= VsUtils.ResolveMefDependency<IVsIdeScope>(_serviceProvider);
            if (_ideScope is VsIdeScope ideScope)
                remove(ideScope);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: evicting cached project scopes failed.");
        }
    }

    private void OnWindowActivated(Window gotFocus, Window lostFocus)
    {
        // DTE classic automation events fire synchronously on the UI thread (single-threaded
        // apartment) — unlike VS.Extensibility's async APIs elsewhere in this codebase, which
        // explicitly warn about background-thread invocation.
        ThreadHelper.ThrowIfNotOnUIThread();

        // Logged unconditionally, synchronously, before the UI-thread hop below — so the log
        // proves whether DTE ever raises this event at all for a given window, independent of
        // whatever the activation-state machine later decides to do with it
        // (without this line, zero reqnroll/documentActivated sends despite the tabs' views being
        // created could not be attributed to WindowActivated never firing versus firing and no-op'ing).
        _logger.LogDebug(
            "VsProjectEventMonitor: WindowActivated fired, gotFocus.Caption={Caption}, document={DocumentPath}",
            TryGetCaption(gotFocus), TryGetDocumentPath(gotFocus));

        FireAndForget(ct => HandleWindowActivatedAsync(gotFocus, ct));
    }

    private async Task HandleWindowActivatedAsync(Window gotFocus, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

        var filePath = gotFocus.Document?.FullName;
        if (string.IsNullOrEmpty(filePath) ||
            !filePath!.EndsWith(".feature", StringComparison.OrdinalIgnoreCase))
            return;

        var action = _activationState.OnWindowActivated(filePath);
        _logger.LogDebug(
            "VsProjectEventMonitor: WindowActivated for {FileName} — state action = {Action}",
            Path.GetFileName(filePath), action);

        if (action != DocumentActivationAction.SendNow)
            return;

        await SendDocumentActivatedAsync(filePath, ct).ConfigureAwait(false);
    }

    // Best-effort, UI-thread-safe reads for the diagnostic log line above — must not throw or
    // block on COM calls that could be unsafe from whatever thread DTE invokes this event on.
    private static string TryGetCaption(Window window)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try { return window.Caption ?? "(null)"; }
        catch (Exception ex) { return $"(error: {ex.Message})"; }
    }

    private static string TryGetDocumentPath(Window window)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try { return window.Document?.FullName ?? "(no document)"; }
        catch (Exception ex) { return $"(error: {ex.Message})"; }
    }

    private void OnBuildDone(vsBuildScope scope, vsBuildAction action)
    {
        // After any successful build re-send all projects so the server gets updated
        // OutputAssemblyPath values and a fresh file-membership baseline (build may have changed
        // conditional compilation/references that affect which files are included).
        if (action == vsBuildAction.vsBuildActionBuild ||
            action == vsBuildAction.vsBuildActionRebuildAll)
        {
            FireAndForget(ct => SendInitialProjectsAsync(ct));
        }
    }

    // ── NuGet restore-finished resend ──────────────────────────────

    /// <summary>
    /// Resolves <see cref="IVsNuGetProjectUpdateEvents"/> via MEF (once) and subscribes to its
    /// <c>SolutionRestoreFinished</c> event so a project whose <c>projectLoaded</c> baseline went out
    /// with an empty, not-yet-known package list (NuGet reported <c>ProjectNotReady</c>) gets a
    /// corrected re-send once NuGet actually finishes restoring — rather than staying misclassified
    /// (no Reqnroll package detected) until the next build or solution reload.
    /// </summary>
    private void EnsureNuGetRestoreResendSubscription()
    {
        // Latched before the thread assert: if this is ever reached off the UI thread the throw
        // must not leave the flag clear, or every subsequent project repeats the failure.
        if (_nugetRestoreResendSubscriptionAttempted)
            return;
        _nugetRestoreResendSubscriptionAttempted = true;
        ThreadHelper.ThrowIfNotOnUIThread();

        _nugetProjectUpdateEvents = VsUtils.ResolveMefDependency<IVsNuGetProjectUpdateEvents>(_serviceProvider);
        if (_nugetProjectUpdateEvents is null)
        {
            _logger.LogDebug(
                "VsProjectEventMonitor: IVsNuGetProjectUpdateEvents not resolvable; a project reporting " +
                "NuGet ProjectNotReady at startup will not be automatically re-sent until the next build.");
            return;
        }

        _nugetProjectUpdateEvents.SolutionRestoreFinished += OnNuGetSolutionRestoreFinished;
        _logger.LogDebug("VsProjectEventMonitor: subscribed to IVsNuGetProjectUpdateEvents.SolutionRestoreFinished.");
    }

    /// <summary>
    /// Re-sends every project's baseline once NuGet's restore finishes — the same broad "just resend
    /// everything" approach <see cref="OnBuildDone"/> already uses, rather than trying to match this
    /// event's project list (an internal NuGet identifier of unspecified shape) back to DTE
    /// <see cref="Project"/> instances. Raised on a threadpool thread per
    /// <see cref="IVsNuGetProjectUpdateEvents"/>'s own docs, so this only ever hops to the UI thread
    /// and defers; it does no COM work itself.
    /// </summary>
    private void OnNuGetSolutionRestoreFinished(IReadOnlyList<string> projects)
        => FireAndForget(ct => SendInitialProjectsAsync(ct));

    // ── Notification builders ─────────────────────────────────────────────────

    private async Task TrySendProjectLoadedAsync(Project project, CancellationToken ct)
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            if (!IsSolutionProject(project))
                return;

            var payload = await VsProjectPayloadBuilder.BuildProjectLoadedParamsJsonAsync(
                project, GetSolutionFolder(), _serviceProvider, _logger, ct);
            await _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollProjectLoaded, payload.Json, ct)
                       .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent projectLoaded for {ProjectName}", project.Name);

            // NuGet wasn't ready yet — this baseline's packageReferences is an empty
            // placeholder, not a real "no Reqnroll package" answer. Subscribe (once) to NuGet's own
            // restore-finished signal so the real package list gets sent once it's known, instead of
            // leaving the project misclassified until the next build or solution reload.
            if (!payload.PackageReferencesReady)
            {
                // The send above used ConfigureAwait(false), so this continuation is no longer on
                // the UI thread; EnsureNuGetRestoreResendSubscription is UI-affine.
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
                EnsureNuGetRestoreResendSubscription();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: failed to send projectLoaded for project.");
        }
    }

    private async Task TrySendProjectUnloadedAsync(Project project, CancellationToken ct)
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            if (!IsSolutionProject(project))
                return;

            var paramsObj = new { projectFile = project.FullName };
            var paramsJson = JsonConvert.SerializeObject(paramsObj, Formatting.None);

            await _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollProjectUnloaded, paramsJson, ct)
                       .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent projectUnloaded for {ProjectName}", project.Name);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: failed to send projectUnloaded.");
        }
    }

    private async Task TrySendProjectFilesAsync(Project project, CancellationToken ct)
    {
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            if (!IsSolutionProject(project))
                return;

            var snapshot = VsProjectPayloadBuilder.ReadProjectFiles(project, _logger);
            // Tracked here, on the UI thread, so a project removed while the send is in flight is not
            // tracked again afterwards.
            TrackMemberFiles(() => _memberFiles.SetProjectFiles(
                snapshot.ProjectFile, snapshot.TargetFrameworkMoniker, snapshot.Files));
            var paramsJson = VsProjectPayloadBuilder.SerializeProjectFilesBaseline(snapshot);
            await _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollProjectFiles, paramsJson, ct)
                       .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent projectFiles baseline for {ProjectName}", project.Name);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "VsProjectEventMonitor: failed to send projectFiles for {ProjectName}", project.Name);
        }
    }

    // ── IVsTrackProjectDocumentsEvents2 (per-file add/remove/rename) ─────────────

    /// <summary>Fires after files are renamed; sends a <c>reqnroll/projectFiles</c> delta reflecting the rename.</summary>
    public int OnAfterRenameFiles(int cProjects, int cFiles, IVsProject[] rgpProjects, int[] rgFirstIndices,
        string[] rgszMkOldNames, string[] rgszMkNewNames, VSRENAMEFILEFLAGS[] rgFlags)
    {
        FireAndForget(ct => HandleRenameFilesAsync(cProjects, cFiles, rgpProjects, rgFirstIndices,
            rgszMkOldNames, rgszMkNewNames, ct));
        return VSConstants.S_OK;
    }

    /// <summary>Fires after files are added; sends a <c>reqnroll/projectFiles</c> delta adding the tracked ones.</summary>
    public int OnAfterAddFilesEx(int cProjects, int cFiles, IVsProject[] rgpProjects, int[] rgFirstIndices,
        string[] rgpszMkDocuments, VSADDFILEFLAGS[] rgFlags)
    {
        FireAndForget(ct => HandleAddOrRemoveFilesAsync(cProjects, cFiles, rgpProjects, rgFirstIndices,
            rgpszMkDocuments, added: true, ct));
        return VSConstants.S_OK;
    }

    /// <summary>Fires after files are removed; sends a <c>reqnroll/projectFiles</c> delta removing the tracked ones.</summary>
    public int OnAfterRemoveFiles(int cProjects, int cFiles, IVsProject[] rgpProjects, int[] rgFirstIndices,
        string[] rgpszMkDocuments, VSREMOVEFILEFLAGS[] rgFlags)
    {
        FireAndForget(ct => HandleAddOrRemoveFilesAsync(cProjects, cFiles, rgpProjects, rgFirstIndices,
            rgpszMkDocuments, added: false, ct));
        return VSConstants.S_OK;
    }

    private async Task HandleRenameFilesAsync(int projectCount, int fileCount, IVsProject[] projects,
        int[] fileStartIndices, string[] oldPaths, string[] newPaths, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

        foreach (var (vsProject, start, count) in GroupByProject(projectCount, fileCount, projects, fileStartIndices))
        {
            var project = ResolveProject(vsProject);
            if (project is null)
                continue;

            var entries = new List<ProjectFileDelta>();
            for (var i = start; i < start + count; i++)
            {
                if (ClassifyRole(oldPaths[i]) is { } oldRole)
                    entries.Add(new ProjectFileDelta(oldPaths[i], oldRole, Added: false));
                if (ClassifyRole(newPaths[i]) is { } newRole)
                    entries.Add(new ProjectFileDelta(newPaths[i], newRole, Added: true));
            }

            if (entries.Count > 0)
                await SendProjectItemDeltaAsync(project, entries, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleAddOrRemoveFilesAsync(int projectCount, int fileCount, IVsProject[] projects,
        int[] fileStartIndices, string[] paths, bool added, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

        foreach (var (vsProject, start, count) in GroupByProject(projectCount, fileCount, projects, fileStartIndices))
        {
            var project = ResolveProject(vsProject);
            if (project is null)
                continue;

            var entries = new List<ProjectFileDelta>();
            for (var i = start; i < start + count; i++)
            {
                if (ClassifyRole(paths[i]) is { } role)
                    entries.Add(new ProjectFileDelta(paths[i], role, added));
            }

            if (entries.Count > 0)
                await SendProjectItemDeltaAsync(project, entries, ct).ConfigureAwait(false);
        }
    }

    private Project? ResolveProject(IVsProject vsProject)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var project = VsUtils.GetProjectFromHierarchy(vsProject as IVsHierarchy);
        return project is not null && IsSolutionProject(project) ? project : null;
    }

    /// <summary>Splits the flat per-call file arrays back into (project, range) groups.</summary>
    internal static IEnumerable<(IVsProject Project, int Start, int Count)> GroupByProject(
        int projectCount, int fileCount, IVsProject[] projects, int[] fileStartIndices)
    {
        for (var i = 0; i < projectCount; i++)
        {
            var start = fileStartIndices[i];
            var end   = i + 1 < projectCount ? fileStartIndices[i + 1] : fileCount;
            if (end > start)
                yield return (projects[i], start, end - start);
        }
    }

    /// <summary>Classifies a file by extension the same way <see cref="VsProjectPayloadBuilder"/> does;
    /// returns <see langword="null"/> for files the membership index does not track.</summary>
    internal static int? ClassifyRole(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".feature", StringComparison.OrdinalIgnoreCase))
            return 0; // ProjectFileRole.Feature
        if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
            return 1; // ProjectFileRole.Binding
        return null;
    }

    /// <summary>Sends the delta for a change Visual Studio reported to a project's items.</summary>
    private async Task SendProjectItemDeltaAsync(Project project, List<ProjectFileDelta> entries, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
        string projectFile, tfm;
        try
        {
            projectFile = project.FullName;
            tfm         = VsUtils.GetTargetFrameworkMoniker(project) ?? string.Empty;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: failed to read the project of a file change.");
            return;
        }

        TrackMemberFiles(() => _memberFiles.ApplyDelta(projectFile, entries));
        await SendProjectFilesDeltaAsync(projectFile, tfm, entries, ct).ConfigureAwait(false);
    }

    private async Task SendProjectFilesDeltaAsync(
        string projectFile, string targetFrameworkMoniker, IReadOnlyCollection<ProjectFileDelta> entries,
        CancellationToken ct)
    {
        var projectName = Path.GetFileNameWithoutExtension(projectFile);
        try
        {
            var paramsJson = VsProjectPayloadBuilder.SerializeProjectFilesDelta(
                projectFile, targetFrameworkMoniker, entries);
            await _pipe.SendNotificationToServerAsync(CustomLspMethodNames.ReqnrollProjectFiles, paramsJson, ct)
                       .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent projectFiles delta ({EntryCount} entrie(s)) for {ProjectName}",
                entries.Count, projectName);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "VsProjectEventMonitor: failed to send projectFiles delta for {ProjectName}", projectName);
        }
    }

    // ── Files changed on disk ─────────────────────────────────────────────────

    // Called on a thread-pool thread; needs no DTE, so it never touches the UI thread.
    private void ReportDiskChanges(IReadOnlyList<ProjectMemberFileChanges> changes)
        => FireAndForget(async ct =>
        {
            foreach (var project in changes.Where(p => p.Files.Count > 0))
            {
                var entries = project.Files
                    .Select(f => new ProjectFileDelta(f.Path, f.Role, f.Kind == MemberFileChangeKind.Restored))
                    .ToList();

                _logger.LogDebug(
                    "VsProjectEventMonitor: {RemovedCount} file(s) deleted and {RestoredCount} restored on disk in {ProjectFile}",
                    entries.Count(e => !e.Added), entries.Count(e => e.Added), project.ProjectFile);

                await SendProjectFilesDeltaAsync(project.ProjectFile, project.TargetFrameworkMoniker, entries, ct)
                    .ConfigureAwait(false);
            }

            // Projects sharing a folder find the same file; the server needs to hear of it once.
            var watched = changes.SelectMany(p => p.WatchedFiles).Distinct().ToList();
            if (watched.Count > 0)
                await SendWatchedFilesChangedAsync(watched, ct).ConfigureAwait(false);
        });

    private async Task SendWatchedFilesChangedAsync(
        IReadOnlyCollection<WatchedFileChange> changes, CancellationToken ct)
    {
        try
        {
            var paramsJson = WatchedFilesNotification.SerializeParams(changes);
            await _pipe.SendNotificationToServerAsync(
                    LspStandardMethodNames.WorkspaceDidChangeWatchedFiles, paramsJson, ct)
                .ConfigureAwait(false);

            _logger.LogDebug(
                "VsProjectEventMonitor: sent didChangeWatchedFiles for {ChangeCount} file(s): {Files}",
                changes.Count, string.Join(", ", changes.Select(c => $"{c.Type} {Path.GetFileName(c.Path)}")));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: failed to send didChangeWatchedFiles.");
        }
    }

    /// <summary>Updates the disk watcher; a failure there must not stop the notification or event around it.</summary>
    private void TrackMemberFiles(Action update)
    {
        try
        {
            update();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VsProjectEventMonitor: updating the file watcher failed.");
        }
    }

    // Query* and SCC events are not part of the file-membership index — no-ops that
    // approve/ignore. Query* methods leave the result arrays untouched (no veto).

    /// <summary>No-op approval — file adds are not vetoed.</summary>
    public int OnQueryAddFiles(IVsProject pProject, int cFiles, string[] rgpszMkDocuments,
        VSQUERYADDFILEFLAGS[] rgFlags, VSQUERYADDFILERESULTS[] pSummaryResult, VSQUERYADDFILERESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>No-op approval — directory adds are not vetoed.</summary>
    public int OnQueryAddDirectories(IVsProject pProject, int cDirectories, string[] rgpszMkDocuments,
        VSQUERYADDDIRECTORYFLAGS[] rgFlags, VSQUERYADDDIRECTORYRESULTS[] pSummaryResult,
        VSQUERYADDDIRECTORYRESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>Fires after directories are added; re-sends the affected projects' baselines.</summary>
    public int OnAfterAddDirectoriesEx(int cProjects, int cDirectories, IVsProject[] rgpProjects,
        int[] rgFirstIndices, string[] rgpszMkDocuments, VSADDDIRECTORYFLAGS[] rgFlags)
    {
        ResendBaselinesForDirectoryChange("add", cProjects, cDirectories, rgpProjects, rgFirstIndices);
        return VSConstants.S_OK;
    }

    /// <summary>No-op approval — file removals are not vetoed.</summary>
    public int OnQueryRemoveFiles(IVsProject pProject, int cFiles, string[] rgpszMkDocuments,
        VSQUERYREMOVEFILEFLAGS[] rgFlags, VSQUERYREMOVEFILERESULTS[] pSummaryResult,
        VSQUERYREMOVEFILERESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>No-op approval — directory removals are not vetoed.</summary>
    public int OnQueryRemoveDirectories(IVsProject pProject, int cDirectories, string[] rgpszMkDocuments,
        VSQUERYREMOVEDIRECTORYFLAGS[] rgFlags, VSQUERYREMOVEDIRECTORYRESULTS[] pSummaryResult,
        VSQUERYREMOVEDIRECTORYRESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>Fires after directories are removed; re-sends the affected projects' baselines.</summary>
    public int OnAfterRemoveDirectories(int cProjects, int cDirectories, IVsProject[] rgpProjects,
        int[] rgFirstIndices, string[] rgpszMkDocuments, VSREMOVEDIRECTORYFLAGS[] rgFlags)
    {
        ResendBaselinesForDirectoryChange("remove", cProjects, cDirectories, rgpProjects, rgFirstIndices);
        return VSConstants.S_OK;
    }

    /// <summary>No-op approval — file renames are not vetoed.</summary>
    public int OnQueryRenameFiles(IVsProject pProject, int cFiles, string[] rgszMkOldNames,
        string[] rgszMkNewNames, VSQUERYRENAMEFILEFLAGS[] rgFlags, VSQUERYRENAMEFILERESULTS[] pSummaryResult,
        VSQUERYRENAMEFILERESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>No-op approval — directory renames are not vetoed.</summary>
    public int OnQueryRenameDirectories(IVsProject pProject, int cDirs, string[] rgszMkOldNames,
        string[] rgszMkNewNames, VSQUERYRENAMEDIRECTORYFLAGS[] rgFlags,
        VSQUERYRENAMEDIRECTORYRESULTS[] pSummaryResult, VSQUERYRENAMEDIRECTORYRESULTS[] rgResults)
        => VSConstants.S_OK;

    /// <summary>Fires after directories are renamed; re-sends the affected projects' baselines.</summary>
    public int OnAfterRenameDirectories(int cProjects, int cDirs, IVsProject[] rgpProjects, int[] rgFirstIndices,
        string[] rgszMkOldNames, string[] rgszMkNewNames, VSRENAMEDIRECTORYFLAGS[] rgFlags)
    {
        ResendBaselinesForDirectoryChange("rename", cProjects, cDirs, rgpProjects, rgFirstIndices);
        return VSConstants.S_OK;
    }

    /// <summary>
    /// A directory event does not enumerate the files inside the folder, and renaming a folder in an
    /// SDK-style project raises only the directory event (no per-file events for its contents), so a full
    /// baseline per affected project is the only way to keep the membership index current. A baseline
    /// replaces the project's membership, so a redundant send is harmless.
    /// </summary>
    private void ResendBaselinesForDirectoryChange(string change, int projectCount, int directoryCount,
        IVsProject[] projects, int[] directoryStartIndices)
    {
        _logger.LogDebug(
            "VsProjectEventMonitor: directory {Change} for {DirectoryCount} directorie(s) in {ProjectCount} project(s); re-sending baselines.",
            change, directoryCount, projectCount);

        FireAndForget(ct => HandleDirectoryChangeAsync(projectCount, directoryCount, projects,
            directoryStartIndices, ct));
    }

    private async Task HandleDirectoryChangeAsync(int projectCount, int directoryCount, IVsProject[] projects,
        int[] directoryStartIndices, CancellationToken ct)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

        // Resolve every project before the first send: the send continues off the UI thread, and
        // ResolveProject is UI-affine.
        var resolved = new List<Project>();
        foreach (var (vsProject, _, _) in GroupByProject(projectCount, directoryCount, projects, directoryStartIndices))
        {
            if (ResolveProject(vsProject) is { } project)
                resolved.Add(project);
        }

        foreach (var project in resolved)
            await TrySendProjectFilesAsync(project, ct).ConfigureAwait(false);
    }

    /// <summary>No-op — source-control status changes do not affect the file-membership index.</summary>
    public int OnAfterSccStatusChanged(int cProjects, int cFiles, IVsProject[] rgpProjects, int[] rgFirstIndices,
        string[] rgpszMkDocuments, uint[] rgdwSccStatus)
        => VSConstants.S_OK;

    // ── Helpers ───────────────────────────────────────────────────────────────

    private string GetSolutionFolder()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var solutionFile = _dte.Solution?.FullName;
        return string.IsNullOrEmpty(solutionFile)
            ? string.Empty
            : Path.GetDirectoryName(solutionFile) ?? string.Empty;
    }

    private static bool IsSolutionProject(Project project)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return VsUtils.IsSolutionProject(project);
    }

    private void FireAndForget(Func<CancellationToken, Task> action)
    {
        var ct = _cts.Token;
        _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await action(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // normal shutdown
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "VsProjectEventMonitor: background task failed.");
            }
        });
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    /// <summary>Unsubscribes from all DTE and project-document events. Must be called on the UI thread.</summary>
    public void Dispose()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_disposed) return;
        _disposed = true;

        _memberFiles.Dispose();

        _cts.Cancel();
        _cts.Dispose();

        _solutionEvents.ProjectAdded   -= OnProjectAdded;
        _solutionEvents.ProjectRemoved -= OnProjectRemoved;
        _solutionEvents.Opened         -= OnSolutionOpened;
        _solutionEvents.AfterClosing   -= OnSolutionClosed;
        _buildEvents.OnBuildDone       -= OnBuildDone;
        _windowEvents.WindowActivated  -= OnWindowActivated;

        if (_nugetProjectUpdateEvents is not null)
            _nugetProjectUpdateEvents.SolutionRestoreFinished -= OnNuGetSolutionRestoreFinished;

        if (_trackProjectDocuments is not null && _trackProjectDocumentsCookie != 0)
            _trackProjectDocuments.UnadviseTrackProjectDocumentsEvents(_trackProjectDocumentsCookie);
    }
}
