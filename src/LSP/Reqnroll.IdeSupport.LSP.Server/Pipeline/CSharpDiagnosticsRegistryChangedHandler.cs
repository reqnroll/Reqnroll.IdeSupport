using MediatR;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Handles the binding-registry-change events and membership baselines and deltas by re-pushing binding-validation
/// diagnostics for every currently-open <c>.cs</c> file owned by the affected
/// project. This is the sole trigger for <c>.cs</c> diagnostics — see
/// <see cref="ICSharpDiagnosticsPublisher"/>'s remarks for the two cases folded into this one
/// republish: a live doc-sync edit (including one that changes only a binding's validity, not
/// its expression or scope/order) and a registry change that didn't originate from this file's
/// own doc-sync events at all (e.g. the connector's startup reconciliation
/// (<see cref="BindingRegistryChangedHandler.RediscoverCsFilesAsync"/>) racing this file's own
/// <c>didOpen</c>).
/// </summary>
/// <remarks>
/// Every open <c>.cs</c> file owned by the project is re-pushed unconditionally on any of these
/// events (not diffed first) — mirroring <see cref="BindingRegistryChangedHandler.ReparseOpenFilesAsync"/>'s
/// equivalent handling for <c>.feature</c> files, and cheap for the same reason: re-aggregating a
/// handful of already-open files' diagnostics from the in-memory registry is far short of
/// whatever just changed the registry in the first place (a connector run, a Roslyn parse, or a
/// membership-index update).
/// <para>
/// Deliberately undiscriminating across the event types rather than implementing each
/// separately: this handler wants "anything about the registry or a file's owner changed", not the
/// finer distinctions the separate events exist to expose to other consumers. A membership delta is
/// included because it can re-attribute an open <c>.cs</c> file to a different project. A delta that
/// removes binding files is handled before or after the purge those removals cause; the purge's own
/// <see cref="BindingRegistryPatchedNotification"/> re-pushes again afterwards, so the final state
/// reflects the purge either way. Handling is idempotent by construction.
/// </para>
/// </remarks>
public sealed class CSharpDiagnosticsRegistryChangedHandler :
    INotificationHandler<BindingRegistryReplacedNotification>,
    INotificationHandler<ProjectMembershipBaselineReceivedNotification>,
    INotificationHandler<BindingRegistryPatchedNotification>,
    INotificationHandler<ProjectMembershipDeltaAppliedNotification>
{
    private readonly ICSharpFileTextCache _csharpFileTextCache;
    private readonly ILspWorkspaceScopeManager _scopeManager;
    private readonly ICSharpDiagnosticsPublisher _publisher;

    /// <summary>Initializes a new instance of the <see cref="CSharpDiagnosticsRegistryChangedHandler"/> class.</summary>
    public CSharpDiagnosticsRegistryChangedHandler(
        ICSharpFileTextCache csharpFileTextCache,
        ILspWorkspaceScopeManager scopeManager,
        ICSharpDiagnosticsPublisher publisher)
    {
        _csharpFileTextCache = csharpFileTextCache;
        _scopeManager = scopeManager;
        _publisher = publisher;
    }

    /// <summary>Re-pushes diagnostics for every open .cs file owned by the affected project.</summary>
    public Task Handle(BindingRegistryReplacedNotification notification, CancellationToken cancellationToken)
        => RepublishForProjectAsync(notification.Project, cancellationToken);

    /// <summary>Re-pushes diagnostics for every open .cs file owned by the affected project.</summary>
    public Task Handle(ProjectMembershipBaselineReceivedNotification notification, CancellationToken cancellationToken)
        => RepublishForProjectAsync(notification.Project, cancellationToken);

    /// <summary>Re-pushes diagnostics for every open .cs file owned by the affected project.</summary>
    public Task Handle(BindingRegistryPatchedNotification notification, CancellationToken cancellationToken)
        => RepublishForProjectAsync(notification.Project, cancellationToken);

    /// <summary>Re-pushes diagnostics for every open .cs file owned by the affected project.</summary>
    public Task Handle(ProjectMembershipDeltaAppliedNotification notification, CancellationToken cancellationToken)
        => RepublishForProjectAsync(notification.Project, cancellationToken);

    private Task RepublishForProjectAsync(LspReqnrollProject project, CancellationToken cancellationToken)
    {
        foreach (var entry in _csharpFileTextCache.All)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsOwnedByProject(entry.Uri, project))
                _publisher.Publish(entry.Uri, version: null);
        }

        return Task.CompletedTask;
    }

    private bool IsOwnedByProject(OmniSharp.Extensions.LanguageServer.Protocol.DocumentUri uri, LspReqnrollProject project)
    {
        if (_scopeManager.HasBaselineForProject(project))
            return _scopeManager.GetProjectsForUri(uri).Contains(project);

        return PathUtils.IsUnderFolder(uri.GetFileSystemPath(), project.ProjectFolder);
    }
}
