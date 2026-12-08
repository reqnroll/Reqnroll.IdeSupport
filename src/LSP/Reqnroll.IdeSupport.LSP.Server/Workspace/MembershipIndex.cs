using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Workspace;

/// <summary>
/// The Q17 project-membership index (path → {<see cref="ProjectKey"/> → <see cref="ProjectFileRole"/>})
/// plus baseline/delta tracking, extracted from <see cref="LspWorkspaceScopeManager"/>. This is a
/// genuinely separate concern from workspace/project lifecycle tracking — the only thing the two
/// share is the ability to resolve a <see cref="ProjectKey"/> back to a live
/// <see cref="LspReqnrollProject"/>, which only the lifecycle side (its <c>_scopes</c> registry)
/// can actually do; that capability is injected as <c>findProjectByKey</c> rather than this class
/// reaching into workspace/project lifecycle state directly.
/// </summary>
internal sealed class MembershipIndex
{
    private readonly IIdeSupportLogger _logger;
    private readonly IMediator _mediator;
    private readonly Func<ProjectKey, LspReqnrollProject?> _findProjectByKey;

    // file → { ProjectKey → ProjectFileRole }
    private readonly Dictionary<FileKey, Dictionary<ProjectKey, ProjectFileRole>> _membership = new();
    private readonly object _membershipLock = new();
    // project key → baseline-received flag
    private readonly ConcurrentDictionary<ProjectKey, bool> _baselineReceived = new();
    // project keys whose baseline arrived before the project itself registered (see
    // HandleProjectFilesAsync / LspWorkspaceScopeManager.HandleProjectLoadedAsync) — the full
    // re-scan that baseline would normally trigger is deferred here until the project loads.
    private readonly ConcurrentDictionary<ProjectKey, bool> _pendingFullRescan = new();

    public MembershipIndex(
        IIdeSupportLogger logger, IMediator mediator, Func<ProjectKey, LspReqnrollProject?> findProjectByKey)
    {
        _logger = logger;
        _mediator = mediator;
        _findProjectByKey = findProjectByKey;
    }

    /// <summary>Handles a <c>reqnroll/projectFiles</c> notification, applying it as a full baseline replacement or an incremental delta to the membership index.</summary>
    public async Task HandleProjectFilesAsync(
        ReqnrollProjectFilesParams parameters,
        CancellationToken cancellationToken)
    {
        var key = MakeKey(parameters.ProjectFile, parameters.TargetFrameworkMoniker);

        if (parameters.Kind == ProjectFilesKind.Delta)
        {
            if (!_baselineReceived.ContainsKey(key))
            {
                _logger.LogVerbose(
                    $"[Membership] Dropping delta for '{parameters.ProjectFile}': " +
                    "no baseline received yet.");
                return;
            }
            ApplyDelta(key, parameters.Files);

            _logger.LogInfo(
                $"[Membership] Applied delta for '{parameters.ProjectFile}' " +
                $"[{parameters.TargetFrameworkMoniker}]: {parameters.Files.Length} change(s).");

            // The membership index alone doesn't drive matching; the binding registry does. So the
            // binding files the delta added or removed travel with the notification, for its
            // handler to discover or purge -- otherwise a new step stays undefined, and a deleted
            // one stays bound, until the next full build. The last entry for a path decides, as it
            // does in the index.
            var bindingEntries = parameters.Files
                .GroupBy(entry => FileKey.FromPath(entry.Path))
                .Select(group => group.Last())
                .Where(entry => entry.Role == ProjectFileRole.Binding)
                .ToList();

            // The delta may re-attribute a file that's already open (e.g. Solution Explorer
            // rename: the client's didClose/didOpen for the new URI typically reaches the server
            // before this delta does, so its first parse/diagnostics pass ran with zero owners).
            // Without this, that already-open buffer would show stale/empty diagnostics until
            // the next full build or solution reload.
            var deltaProject = _findProjectByKey(key);
            if (deltaProject is not null)
            {
                // See BindingRegistryProviderRouter.OnProviderChanged: discarding
                // the Publish Task would not actually defer it off this call stack.
                // CancellationToken.None, not the incoming `cancellationToken`: that token is
                // scoped to this notification's own request lifetime, which FireAndForget's
                // background continuation deliberately outlives. Forwarding it would let the
                // publish get silently cancelled the moment the request completes -- before the
                // backgrounded work even runs -- defeating the notification entirely.
                FireAndForgetExtensions.FireAndForget(
                    () => _mediator.Publish(
                        new ProjectMembershipDeltaAppliedNotification(deltaProject)
                        {
                            AddedBindingPaths = bindingEntries.Where(e => e.Added).Select(e => e.Path).ToList(),
                            RemovedBindingPaths = bindingEntries.Where(e => !e.Added).Select(e => e.Path).ToList()
                        },
                        CancellationToken.None),
                    _logger, nameof(HandleProjectFilesAsync));
            }
            return;
        }

        // Baseline: replace this project's contribution wholesale.
        lock (_membershipLock)
        {
            // Remove the project from every path it previously claimed.
            foreach (var file in _membership.Keys.ToList())
            {
                var owners = _membership[file];
                if (owners.Remove(key) && owners.Count == 0)
                    _membership.Remove(file);
            }

            // Add all incoming paths.
            foreach (var entry in parameters.Files)
            {
                var file = FileKey.FromPath(entry.Path);
                if (!_membership.TryGetValue(file, out var owners))
                {
                    owners = new Dictionary<ProjectKey, ProjectFileRole>();
                    _membership[file] = owners;
                }
                owners[key] = entry.Role;
            }
        }

        _baselineReceived[key] = true;

        _logger.LogInfo(
            $"[Membership] Baseline received for '{parameters.ProjectFile}' " +
            $"[{parameters.TargetFrameworkMoniker}]: {parameters.Files.Length} file(s).");

        // Announce the baseline so everything derived with incomplete ownership is redone.
        var project = _findProjectByKey(key);
        if (project is not null)
        {
            // See BindingRegistryProviderRouter.OnProviderChanged: discarding
            // the Publish Task would not actually defer it off this call stack.
            // CancellationToken.None -- see the delta branch above for why.
            FireAndForgetExtensions.FireAndForget(
                () => _mediator.Publish(new ProjectMembershipBaselineReceivedNotification(project), CancellationToken.None),
                _logger, nameof(HandleProjectFilesAsync));
        }
        else
        {
            // The baseline raced ahead of `reqnroll/projectLoaded`: any .cs
            // buffers already synced for this project were evaluated against zero known
            // owners and, absent this flag, would never be re-evaluated once the project
            // actually registers. LspWorkspaceScopeManager checks this flag (via
            // TryConsumePendingFullRescan) and fires the deferred re-scan itself.
            _pendingFullRescan[key] = true;
            _logger.LogVerbose(
                $"[Membership] No live project found for '{parameters.ProjectFile}'; " +
                "re-scan deferred until the project loads.");
        }
    }

    /// <summary>Looks up every project that claims <paramref name="uri"/> via the membership index (does not fall back to folder-prefix matching).</summary>
    public IReadOnlyCollection<LspReqnrollProject> GetProjectsForUri(DocumentUri uri)
    {
        var file = FileKey.FromUri(uri.ToString());
        if (!file.IsFilePath)
            return [];

        List<ProjectKey> keySnapshot;
        lock (_membershipLock)
        {
            if (!_membership.TryGetValue(file, out var owners) || owners.Count == 0)
                return [];
            keySnapshot = owners.Keys.ToList();
        }

        var result = new List<LspReqnrollProject>(keySnapshot.Count);
        foreach (var key in keySnapshot)
        {
            var project = _findProjectByKey(key);
            if (project is not null)
                result.Add(project);
        }
        return result;
    }

    /// <summary>Returns whether <paramref name="filePath"/> (an already-resolved, non-empty local path) has any entry in the membership index at all.</summary>
    public bool IsPathOwned(string filePath)
    {
        var file = FileKey.FromPath(filePath);
        lock (_membershipLock)
        {
            return _membership.ContainsKey(file);
        }
    }

    /// <summary>Returns whether a baseline has been received for <paramref name="key"/>.</summary>
    public bool HasBaseline(ProjectKey key) => _baselineReceived.ContainsKey(key);

    /// <summary>Returns whether <paramref name="project"/> has received its initial full membership baseline yet.</summary>
    public bool HasBaselineForProject(LspReqnrollProject project)
        => HasBaseline(MakeKey(project));

    /// <summary>Returns every file path in the membership index that <paramref name="project"/> owns with the <see cref="ProjectFileRole.Feature"/> role.</summary>
    public IReadOnlyCollection<string> GetIndexedFeatureFiles(LspReqnrollProject project)
        => GetFilesByRole(project, ProjectFileRole.Feature);

    /// <summary>Returns every file path in the membership index that <paramref name="project"/> owns with the <see cref="ProjectFileRole.Binding"/> role.</summary>
    public IReadOnlyCollection<string> GetBindingFilePathsForProject(LspReqnrollProject project)
        => GetFilesByRole(project, ProjectFileRole.Binding);

    private IReadOnlyCollection<string> GetFilesByRole(LspReqnrollProject project, ProjectFileRole role)
    {
        var key = MakeKey(project);
        lock (_membershipLock)
        {
            return _membership
                .Where(kvp =>
                    kvp.Value.TryGetValue(key, out var r) &&
                    r == role)
                .Select(kvp => kvp.Key.Value)
                .ToList();
        }
    }

    /// <summary>
    /// Removes and returns whether <paramref name="project"/> had a full re-scan deferred for it
    /// (its membership baseline arrived before the project itself registered — see
    /// <see cref="HandleProjectFilesAsync"/>). Callers (specifically
    /// <see cref="LspWorkspaceScopeManager.HandleProjectLoadedAsync"/>) are responsible for
    /// actually firing that re-scan when this returns <see langword="true"/>.
    /// </summary>
    public bool TryConsumePendingFullRescan(LspReqnrollProject project)
        => _pendingFullRescan.TryRemove(MakeKey(project), out _);

    private void ApplyDelta(ProjectKey key, ProjectFileEntry[] entries)
    {
        lock (_membershipLock)
        {
            foreach (var entry in entries)
            {
                var file = FileKey.FromPath(entry.Path);
                if (entry.Added)
                {
                    if (!_membership.TryGetValue(file, out var owners))
                    {
                        owners = new Dictionary<ProjectKey, ProjectFileRole>();
                        _membership[file] = owners;
                    }
                    owners[key] = entry.Role;
                }
                else
                {
                    if (_membership.TryGetValue(file, out var owners))
                    {
                        owners.Remove(key);
                        if (owners.Count == 0)
                            _membership.Remove(file);
                    }
                }
            }
        }
    }

    // ProjectKey compares project files by FileKey, so the path needs no normalising here.
    private static ProjectKey MakeKey(string projectFile, string tfm)
        => new(projectFile, tfm);

    private static ProjectKey MakeKey(LspReqnrollProject project)
        => new(project.ProjectFullName, project.TargetFrameworkMoniker);

    /// <summary>
    /// The normalised spelling of a file path, as the paths this index returns are spelled: the
    /// <see cref="FileKey.Value"/> of the path. A path that is not fully qualified on this machine
    /// (a foreign PDB path) is left as it is rather than rebased onto the local drive.
    /// </summary>
    internal static string NormaliseFilePath(string path) => FileKey.FromPath(path).Value;
}
