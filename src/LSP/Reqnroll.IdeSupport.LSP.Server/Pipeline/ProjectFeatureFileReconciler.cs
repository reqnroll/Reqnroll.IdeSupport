using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using System.Diagnostics;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Re-derives the feature-file state of one project: drops the match sets of files that are no longer
/// part of it, reparses its open feature files and rescans its closed ones, so that tags, match sets
/// and usage counts reflect the project's current registry, configuration and membership.
/// </summary>
/// <remarks>
/// This is the shared step that every reason for a project's feature files becoming stale calls, so none
/// of them has to publish another component's event to get it: a registry replacement or patch, a
/// project configuration change, an applied membership delta.
/// </remarks>
public interface IProjectFeatureFileReconciler
{
    /// <summary>
    /// Drops the match sets of files that left <paramref name="project"/>, reparses every open feature
    /// file it owns now, and schedules a debounced rescan of its closed ones followed by a code-lens
    /// refresh, so a burst of calls collapses into one rescan.
    /// </summary>
    Task ReconcileIncrementallyAsync(LspReqnrollProject project, CancellationToken cancellationToken);

    /// <summary>
    /// Drops the match sets of files that left <paramref name="project"/>, rescans every closed feature
    /// file of it inline, then schedules a reparse of every open one. Returns the number of closed files
    /// attempted and open files scheduled.
    /// </summary>
    Task<(int ScannedClosedFiles, int ScheduledOpenFiles)> ReconcileFullyAsync(
        LspReqnrollProject project, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IProjectFeatureFileReconciler"/>
public sealed class ProjectFeatureFileReconciler : IProjectFeatureFileReconciler
{
    private readonly IDocumentBufferService        _documentBufferService;
    private readonly IGherkinDocumentTaggerService _taggerService;
    private readonly ILspWorkspaceScopeManager     _scopeManager;
    private readonly ILanguageServerFacade         _languageServer;
    private readonly ClientIdeContext              _clientIde;
    private readonly IFeatureDocumentReparser      _reparser;
    private readonly IFeatureRescanDebouncer       _rescanDebouncer;
    private readonly IParseCoordinator             _parseCoordinator;
    private readonly IIdeSupportLogger             _logger;
    private readonly IFileSystemForIDE             _fileSystem;
    private readonly IDocumentGenerations          _documentGenerations;
    private readonly IBindingMatchService          _bindingMatchService;
    private readonly IOperationDurationRecorder    _recorder;

    /// <summary>Initializes a new instance of the <see cref="ProjectFeatureFileReconciler"/> class.</summary>
    public ProjectFeatureFileReconciler(
        IDocumentBufferService documentBufferService,
        IGherkinDocumentTaggerService taggerService,
        ILspWorkspaceScopeManager scopeManager,
        ILanguageServerFacade languageServer,
        ClientIdeContext clientIde,
        IFeatureDocumentReparser reparser,
        IFeatureRescanDebouncer rescanDebouncer,
        IParseCoordinator parseCoordinator,
        IIdeSupportLogger logger,
        IFileSystemForIDE fileSystem,
        IDocumentGenerations documentGenerations,
        IBindingMatchService bindingMatchService,
        IOperationDurationRecorder? recorder = null)
    {
        _documentBufferService = documentBufferService;
        _taggerService         = taggerService;
        _scopeManager          = scopeManager;
        _languageServer        = languageServer;
        _clientIde             = clientIde;
        _reparser              = reparser;
        _rescanDebouncer       = rescanDebouncer;
        _parseCoordinator      = parseCoordinator;
        _logger                = logger;
        _fileSystem            = fileSystem;
        _documentGenerations   = documentGenerations;
        _bindingMatchService   = bindingMatchService;
        _recorder              = recorder ?? NullOperationDurationRecorder.Instance;
    }

    /// <inheritdoc/>
    public async Task ReconcileIncrementallyAsync(
        LspReqnrollProject project,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var reparsedFileCount = 0;
        try
        {
            EvictDepartedFeatureFiles(project);

            // An incremental Roslyn patch that changed a binding's matched expression (added,
            // removed, or edited), a configuration change, or a membership delta. Closed feature
            // files' cached usage counts are now potentially stale, but re-running the whole-project rescan on every
            // keystroke would be wasteful, so it's debounced: a burst of triggers collapses into
            // one rescan after they settle.
            // (That debounced scan runs after this method returns, so its own file count is not
            // part of this measurement — ScanClosedFilesAsync's own Measure/Record call
            // still logs it, just under a PERF line timestamped later.)
            _rescanDebouncer.ScheduleRescan(project, async ct =>
            {
                await ScanClosedFilesAsync(project, ct).ConfigureAwait(false);
                await RequestCodeLensRefreshAsync(project, isFullReplacement: false, ct).ConfigureAwait(false);
            });

            reparsedFileCount = await ScheduleOpenFileReparsesAsync(project, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _recorder.Record(
                InternalLspMethodNames.InternalBindingRegistryReconcile,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                detail: $"reparsedFiles={reparsedFileCount}");
        }
    }

    /// <inheritdoc/>
    public async Task<(int ScannedClosedFiles, int ScheduledOpenFiles)> ReconcileFullyAsync(
        LspReqnrollProject project, CancellationToken cancellationToken)
    {
        EvictDepartedFeatureFiles(project);
        var scanned = await ScanClosedFilesAsync(project, cancellationToken).ConfigureAwait(false);
        var scheduled = await ScheduleOpenFileReparsesAsync(project, cancellationToken).ConfigureAwait(false);
        return (scanned, scheduled);
    }

    /// <summary>
    /// Drops the match sets kept for <paramref name="project"/> whose document its membership no longer
    /// lists (a deleted, excluded or renamed feature file), so they stop counting as step usages. Other
    /// owners of a linked file keep theirs.
    /// </summary>
    /// <remarks>
    /// Compares what is cached with what the membership index holds now, rather than acting on what one
    /// notification said was removed: membership changes are handled in the background, so the handling
    /// of a removal can run after a later change has already added the file back.
    /// An open document keeps its buffer until the client closes it. It is reparsed only when another
    /// project still owns it; without an owner, a reparse would cache it again.
    /// </remarks>
    private void EvictDepartedFeatureFiles(LspReqnrollProject project)
    {
        if (!_scopeManager.HasBaselineForProject(project))
            return;

        var owner = new ProjectOwner(project.ProjectFullName, project.TargetFrameworkMoniker);
        // The filter lets entries of unknown owners through as well, hence the second check.
        foreach (var matchSet in _bindingMatchService.GetAll([owner]).Where(s => s.Owner == owner))
        {
            var uri = DocumentUri.Parse(matchSet.DocumentId);
            if (!_scopeManager.HasLeftProject(uri, project))
                continue;

            _bindingMatchService.Invalidate(matchSet.Key);
            _logger.LogVerbose(
                $"FeatureFileReconcile — '{uri}' is no longer part of '{project.ProjectName}'; dropped its match set.");

            if (_documentBufferService.TryGet(uri, out _) && _scopeManager.ResolveOwners(uri).Count > 0)
                _parseCoordinator.Schedule(uri, ct => _reparser.ReparseIfOpenAsync(uri, ct));
        }
    }

    /// <summary>Asks the client to re-pull C# step code lenses. See <see cref="CodeLensRefreshRequester"/> for the VS/non-VS branching and <see cref="Features.CodeLens.RefreshCodeLensParams.IsFullReplacement"/> for why <paramref name="isFullReplacement"/> matters.</summary>
    private Task RequestCodeLensRefreshAsync(
        LspReqnrollProject project, bool isFullReplacement, CancellationToken cancellationToken) =>
        CodeLensRefreshRequester.RequestRefreshAsync(
            _languageServer, _clientIde, _logger, project.ProjectName, isFullReplacement, cancellationToken);

    /// <summary>
    /// Hard cap on how many closed feature files one full-replacement scan will process. On a workspace with more closed feature files than this, the excess files simply
    /// keep whatever match-cache state they already had (stale cached usage counts until the
    /// next full rebuild) rather than the scan growing unbounded with workspace size — an
    /// unbounded loop here would be the only one in the reconciliation pipeline, and one was
    /// confirmed live to peg a CPU core on a stress corpus with ~1,300 scenario nodes in a single file (a different
    /// axis of size than this cap addresses, but the same class of problem: nothing bounded the
    /// worst case).
    /// </summary>
    internal const int MaxClosedFeatureFilesPerScan = 2000;

    /// <summary>
    /// Wall-clock budget for one full-replacement scan, independent of file count —
    /// bounds the cost even when file count is modest but reads are slow (e.g. a network drive).
    /// Backstop, not a substitute for <see cref="MaxClosedFeatureFilesPerScan"/>: the two bound
    /// different failure shapes (too many files vs. slow individual reads).
    /// </summary>
    internal static readonly TimeSpan MaxScanDuration = TimeSpan.FromSeconds(30);

    /// <summary>Returns the number of closed feature files actually attempted, for the caller's PERF-line size tag — may be less than the full closed-file set if the cap or timeout below cut the scan short.</summary>
    private async Task<int> ScanClosedFilesAsync(
        LspReqnrollProject project,
        CancellationToken cancellationToken)
    {
        var allFeatureFiles = _scopeManager.GetFeatureFilePaths(project, _fileSystem);

        // Skip files already open — ScheduleOpenFileReparsesAsync will handle those via the buffer.
        var openUris = _documentBufferService.All
            .Select(b => b.Uri.GetFileSystemPath())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var closedFiles = allFeatureFiles
            .Where(f => !openUris.Contains(f))
            .ToList();

        if (closedFiles.Count > MaxClosedFeatureFilesPerScan)
        {
            _logger.LogWarning(
                $"FeatureFileReconcile — project '{project.ProjectName}' has {closedFiles.Count} " +
                $"closed feature file(s), exceeding the {MaxClosedFeatureFilesPerScan}-file scan " +
                "bound — scanning the first " +
                $"{MaxClosedFeatureFilesPerScan}; the remainder keep their existing cached usage " +
                "counts until the next full rebuild.");
            closedFiles = closedFiles.Take(MaxClosedFeatureFilesPerScan).ToList();
        }

        _logger.LogInfo(
            $"FeatureFileReconcile — scanning {closedFiles.Count} closed feature file(s) " +
            $"for project '{project.ProjectName}'.");

        // Linked to the caller's own token so genuine external cancellation still propagates;
        // CancelAfter is this method's own backstop against a slow scan, not a replacement for
        // that (without it this loop would have no way to bound its own wall-clock cost).
        // A cancellation here breaks the loop rather than throwing: the caller still
        // needs to reparse open files and request a code-lens refresh afterward regardless of
        // whether the closed-file scan finished, timed out, or was externally cancelled.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(MaxScanDuration);
        var scanToken = timeoutCts.Token;

        var attempted = 0;
        foreach (var filePath in closedFiles)
        {
            if (scanToken.IsCancellationRequested)
            {
                var reason = cancellationToken.IsCancellationRequested ? "was cancelled" : "timed out";
                _logger.LogWarning(
                    $"FeatureFileReconcile — project '{project.ProjectName}' scan {reason} after " +
                    $"{attempted} of {closedFiles.Count} file(s).");
                break;
            }

            attempted++;
            try
            {
                var uri = DocumentUri.FromFileSystemPath(filePath);
                // Read before the text, so the stamp is never newer than the content it describes.
                var contentGeneration = _documentGenerations.Current(uri.ToString());
                var text = await _fileSystem.File.ReadAllTextAsync(filePath, scanToken).ConfigureAwait(false);
                await _taggerService.ScanClosedFileAsync(uri, text, project, contentGeneration).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (scanToken.IsCancellationRequested)
            {
                var reason = cancellationToken.IsCancellationRequested ? "was cancelled" : "timed out";
                _logger.LogWarning(
                    $"FeatureFileReconcile — project '{project.ProjectName}' scan {reason} mid-read " +
                    $"after {attempted} of {closedFiles.Count} file(s).");
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning($"FeatureFileReconcile — could not scan '{filePath}': {ex.Message}");
            }
        }

        return attempted;
    }

    /// <summary>Returns the number of open feature files scheduled for reparse, for the caller's PERF-line size tag.</summary>
    /// <remarks>
    /// Routes each buffer's reparse through <see cref="IParseCoordinator"/> instead of
    /// awaiting it inline: this reconciliation is usually already reached via a detached path
    /// (<c>BindingRegistryProviderRouter.OnProviderChanged</c> publishes through
    /// <c>FireAndForgetExtensions.FireAndForget</c>), so routing through the coordinator here isn't about freeing a
    /// dispatch lane -- it's so <c>FoldingRangeHandler</c>/<c>DocumentSymbolHandler</c>'s
    /// <c>WaitForReadyAsync</c> calls see a pending entry for a URI whether the reparse was
    /// triggered by a direct edit to that file or, as here, by a <c>.cs</c>-driven registry
    /// cascade reconciling it. Without this, the same no-refresh-capability race those two
    /// handlers guard against for direct edits would remain completely unaddressed for this path.
    /// As a result this now returns the number of files *scheduled*, not completed — the actual
    /// reparses run after this method (and its callers) return, so their duration is no longer
    /// part of this method's own timing.
    /// </remarks>
    private Task<int> ScheduleOpenFileReparsesAsync(
        LspReqnrollProject project,
        CancellationToken cancellationToken)
    {
        // Select open feature buffers that belong to the changed project.
        // Use the membership index when a baseline has been received (I1); fall back to
        // folder-prefix for projects that haven't sent reqnroll/projectFiles.
        var affectedBuffers = _documentBufferService.All
            .Where(b => _scopeManager.IsOwnedBy(b.Uri, project) && IsPrimaryOwner(b.Uri, project))
            .ToList();

        if (affectedBuffers.Count == 0)
        {
            _logger.LogVerbose(
                $"FeatureFileReconcile — no open feature files to reparse for '{project.ProjectName}'.");
            return Task.FromResult(0);
        }

        _logger.LogInfo(
            $"FeatureFileReconcile — scheduling reparse of {affectedBuffers.Count} open feature " +
            $"file(s) for project '{project.ProjectName}'.");

        foreach (var buffer in affectedBuffers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = buffer.Uri;
            // No version is captured: only the newest request for a document is kept, so the reparse must read the
            // buffer as it is when it runs. A version captured here could be older than an edit that arrives before
            // Schedule, and this request would then replace that edit's reparse with one that is skipped as stale.
            _parseCoordinator.Schedule(uri, ct => _reparser.ReparseIfOpenAsync(uri, ct));
        }

        return Task.FromResult(affectedBuffers.Count);
    }

    /// <summary>
    /// Whether <paramref name="project"/> is the <em>primary</em> owner of <paramref name="uri"/> —
    /// the only owner whose registry change can affect this open document.
    /// </summary>
    /// <remarks>
    /// A feature file linked into several projects has one owner per project, but an <em>open</em>
    /// document's match set is computed against its primary owner's registry and stored under the
    /// primary owner's key (see <c>GherkinDocumentTaggerService.ParseAsync</c>) — so a reparse
    /// driven by a non-primary owner's registry change recomputes a byte-identical match set into
    /// the identical cache key. That is pure waste, and until <c>ParseCoordinator</c> was fixed it
    /// was also the pair of same-URI parses that raced each other during startup. Nothing is lost
    /// by skipping it: the non-primary owner's own <c>(uri, project)</c> entry is not refreshed
    /// while the file is open either way, because <see cref="ScanClosedFilesAsync"/> skips open
    /// files by design (the open buffer's pipeline owns that URI).
    /// Falls back to "yes" when no primary owner resolves at all, so a project whose baseline has
    /// not arrived still reparses its files rather than silently skipping them.
    /// </remarks>
    private bool IsPrimaryOwner(DocumentUri uri, LspReqnrollProject project)
    {
        var primary = _scopeManager.ResolvePrimaryOwner(uri);
        if (primary is null)
            return true;

        if (string.Equals(primary.ProjectFullName, project.ProjectFullName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(primary.TargetFrameworkMoniker, project.TargetFrameworkMoniker, StringComparison.Ordinal))
            return true;

        _logger.LogVerbose(
            $"FeatureFileReconcile — skipping reparse of '{uri}' for '{project.ProjectName}': " +
            $"'{primary.ProjectName}' is its primary owner and owns its match set.");
        return false;
    }
}
