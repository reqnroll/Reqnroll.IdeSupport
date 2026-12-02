using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Performance;
namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Handles <see cref="ReqnrollConfigChangedNotification"/> by re-parsing every open
/// feature file that belongs to the affected workspace root, then publishing a
/// <see cref="MatchCacheChangedNotification"/> for each so that semantic tokens
/// (and any other consumers) are refreshed.
/// </summary>
/// <remarks>
/// Routes each buffer's reparse through <see cref="IParseCoordinator"/> rather than
/// awaiting it inline, matching every other open-document reparse path
/// (<see cref="Features.TextSync.TextDocumentSyncHandler"/>,
/// <see cref="BindingRegistryChangedHandler.ReparseOpenFilesAsync"/>). Without this, a
/// <c>reqnroll.json</c>/<c>.editorconfig</c> save landing while a <c>didChange</c> reparse is
/// already in flight for the same URI could run two concurrent <c>ParseAsync</c> calls against
/// the same document — the shape the coordinator prevents for the didChange/registry-cascade paths. It also means
/// <see cref="Features.Folding.FoldingRangeHandler"/>/<see cref="Features.DocumentOutline.DocumentSymbolHandler"/>'s
/// <c>WaitForReadyAsync</c> calls — the only guard those two refresh-incapable pull handlers have
/// against reading a stale buffer — now see a pending entry for a config-driven reparse, not just
/// a direct-edit one.
/// <para>
/// The actual parse-then-publish pair is delegated to <see cref="IFeatureDocumentReparser"/>
/// rather than implemented here directly, so the pair is not duplicated across reparse-triggering handlers.
/// </para>
/// </remarks>
public class ReqnrollConfigChangedHandler : INotificationHandler<ReqnrollConfigChangedNotification>
{
    private readonly IDocumentBufferService _documentBufferService;
    private readonly IFeatureDocumentReparser _reparser;
    private readonly IParseCoordinator _parseCoordinator;
    private readonly IIdeSupportLogger _logger;
    private readonly IProjectConfigGenerations _configGenerations;
    private readonly IOperationDurationRecorder _recorder;
    private readonly IProjectFeatureFileReconciler _featureFileReconciler;

    /// <summary>Initializes a new instance of the <see cref="ReqnrollConfigChangedHandler"/> class.</summary>
    public ReqnrollConfigChangedHandler(
        IDocumentBufferService documentBufferService,
        IFeatureDocumentReparser reparser,
        IParseCoordinator parseCoordinator,
        IIdeSupportLogger logger,
        IProjectConfigGenerations configGenerations,
        IProjectFeatureFileReconciler featureFileReconciler,
        IOperationDurationRecorder? recorder = null)
    {
        _featureFileReconciler = featureFileReconciler;
        _documentBufferService = documentBufferService;
        _reparser = reparser;
        _parseCoordinator = parseCoordinator;
        _logger = logger;
        _configGenerations = configGenerations;
        _recorder = recorder ?? NullOperationDurationRecorder.Instance;
    }

    /// <summary>Handles an internal <see cref="ReqnrollConfigChangedNotification"/> (a <c>reqnroll.json</c> edit) by scheduling a reparse of every open feature-file buffer under the affected workspace root.</summary>
    public async Task Handle(ReqnrollConfigChangedNotification notification, CancellationToken cancellationToken)
    {
        // A project's configuration decides how all of its feature files parse, including closed ones and
        // linked ones outside the project folder. The feature-file reconciler selects exactly that set
        // (open files by owning project, closed files by rescan), so a project-level change goes through
        // it instead of a second, folder-based selection.
        if (notification.Project is { } project)
        {
            _logger.LogInfo($"ReqnrollConfigChanged for project '{project.ProjectName}' — reconciling its feature files.");
            // Bumped before the reconcile starts, so every derivation it triggers reads the new
            // generation. The workspace-root path below needs no bump: nothing publishes it with a
            // configuration change.
            _configGenerations.Bump(new ProjectOwner(project.ProjectFullName, project.TargetFrameworkMoniker));
            await _featureFileReconciler.ReconcileIncrementallyAsync(project, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        // Performance Verification (Layer 4): time the reqnroll.json-change reconciliation. Now
        // measures only the (near-instant) scheduling of each reparse, not the reparses
        // themselves -- mirrors BindingRegistryChangedHandler.ReparseOpenFilesAsync's equivalent
        // note, since the actual parse work now runs after this method returns.
        using var _perf = _recorder.Measure(InternalLspMethodNames.InternalReqnrollConfigReconcile);

        var affectedBuffers = _documentBufferService.All
            .Where(b => IsUnderWorkspaceRoot(b.Uri, notification.WorkspaceRootPath))
            .ToList();

        if (affectedBuffers.Count == 0)
        {
            _logger.LogVerbose($"ReqnrollConfigChanged for '{notification.WorkspaceRootPath}' — no open feature files to reparse.");
            return;
        }

        _logger.LogInfo($"ReqnrollConfigChanged for '{notification.WorkspaceRootPath}' — scheduling reparse of {affectedBuffers.Count} feature file(s).");

        foreach (var buffer in affectedBuffers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = buffer.Uri;
            // No version is captured: only the newest request for a document is kept, so the reparse must read the
            // buffer as it is when it runs. A version captured here could be older than an edit that arrives before
            // Schedule, and this request would then replace that edit's reparse with one that is skipped as stale.
            _parseCoordinator.Schedule(uri, ct => _reparser.ReparseIfOpenAsync(uri, ct));
        }
    }

    private static bool IsUnderWorkspaceRoot(DocumentUri uri, string workspaceRootPath)
        => PathUtils.IsUnderFolder(uri.GetFileSystemPath(), workspaceRootPath);
}
