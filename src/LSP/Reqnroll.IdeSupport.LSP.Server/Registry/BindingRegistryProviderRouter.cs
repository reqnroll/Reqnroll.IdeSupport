using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Logging;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Registry;

/// <summary>
/// Singleton <see cref="IProjectBindingRegistryLookup"/> registered in the DI container.
/// Owns one <see cref="ConnectorBindingRegistryProvider"/> per <see cref="LspReqnrollProject"/>
/// and routes registry lookups to the provider that owns the requested document's project.
/// </summary>
/// <remarks>
/// <para>
/// Subscribes to <see cref="ILspWorkspaceScopeManager.ProjectDiscovered"/> /
/// <see cref="ILspWorkspaceScopeManager.ProjectRemoved"/> so that per-project providers
/// are created and torn down automatically as the IDE glue sends project notifications.
/// </para>
/// <para>
/// The per-project provider is also stored in
/// <see cref="LspReqnrollProject.Properties"/>[<c>typeof(ConnectorBindingRegistryProvider)</c>]
/// so that <see cref="Handlers.ProtocolHandlers.WatchedFilesHandler"/> can reach it
/// for output-assembly change events without going through this singleton.
/// </para>
/// <para>
/// Registries are intentionally <b>not</b> merged: step definitions belong to a single
/// project and a feature file should only be matched against the bindings of its own project.
/// <see cref="GetRegistryForUri"/> routes to the correct per-project registry via
/// <see cref="ILspWorkspaceScopeManager.ResolvePrimaryOwner"/> (primary-owner resolution /
/// shared-feature scoping 2A: deterministic home-project rule; no nondeterminism from
/// baseline-arrival order).
/// </para>
/// <para>
/// When any project's registry changes the router publishes a
/// <see cref="BindingRegistryReplacedNotification"/> (full connector run) or
/// <see cref="BindingRegistryPatchedNotification"/> (incremental Roslyn patch) via MediatR
/// so that open feature files belonging to that project are re-parsed and semantic
/// tokens refreshed.
/// </para>
/// </remarks>
public sealed class BindingRegistryProviderRouter : IProjectBindingRegistryLookup, IDisposable
{
    private readonly ILspWorkspaceScopeManager _scopeManager;
    private readonly IMediator                 _mediator;
    private readonly IBindingMatchService      _matchService;
    private readonly IIdeSupportLogger            _logger;
    private readonly ILspTelemetryService?     _telemetryService;
    private readonly IFileSystemForIDE         _fileSystem;
    private readonly IProjectFeatureFileLookup _featureFileLookup;
    private readonly IBindingSourceFileProvider? _sourceFileProvider;
    private readonly IClientOutputLog? _clientOutputLog;

    // Store (provider, handler) together so Dispose can unsubscribe by the exact delegate
    // that was passed to += in OnProjectDiscovered.
    private readonly ConcurrentDictionary<
        LspReqnrollProject,
        (ConnectorBindingRegistryProvider Provider, EventHandler<bool> Handler)>
        _entries = new();

    /// <summary>Initializes a new instance of the <see cref="BindingRegistryProviderRouter"/> class.</summary>
    public BindingRegistryProviderRouter(
        ILspWorkspaceScopeManager scopeManager,
        IMediator mediator,
        IBindingMatchService matchService,
        IIdeSupportLogger logger,
        IFileSystemForIDE fileSystem,
        ILspTelemetryService? telemetryService = null,
        ICSharpFileTextCache? csharpFileTextCache = null,
        IClientOutputLog? clientOutputLog = null)
    {
        _scopeManager = scopeManager;
        _mediator     = mediator;
        _matchService = matchService;
        _logger       = logger;
        _fileSystem   = fileSystem;
        _telemetryService = telemetryService;
        _clientOutputLog = clientOutputLog;

        _featureFileLookup = new MembershipIndexFeatureFileLookup(scopeManager);

        // Source files for the providers' source-level fallback when the connector cannot
        // discover bindings. Without the open-buffer cache there is no fallback.
        _sourceFileProvider = csharpFileTextCache is null
            ? null
            : new CsFileReconciliationSelector(scopeManager, csharpFileTextCache, fileSystem, logger);

        scopeManager.ProjectDiscovered += OnProjectDiscovered;
        scopeManager.ProjectRemoved    += OnProjectRemoved;
    }

    // ── IProjectBindingRegistryLookup ─────────────────────────────────────────

    /// <inheritdoc/>
    public ProjectBindingRegistry GetRegistryForUri(DocumentUri uri)
    {
        // Primary-owner resolution / shared-feature scoping 2A: use the deterministic primary
        // owner (home-project rule) instead of nondeterministic FirstOrDefault() on the full
        // owner set.
        var project = _scopeManager.ResolvePrimaryOwner(uri);
        if (project is null)
            return ProjectBindingRegistry.Invalid;

        return project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
               && obj is ConnectorBindingRegistryProvider provider
            ? provider.Current
            : ProjectBindingRegistry.Invalid;
    }

    /// <inheritdoc/>
    public IReadOnlyList<(string ProjectName, ProjectOwner Owner, ProjectBindingRegistry Registry)> GetAllRegistries()
    {
        return _entries
            .Select(kvp => (
                kvp.Key.ProjectName,
                new ProjectOwner(kvp.Key.ProjectFullName, kvp.Key.TargetFrameworkMoniker),
                kvp.Value.Provider.Current))
            .ToList();
    }

    /// <inheritdoc/>
    public bool HasBindingAtLocation(DocumentUri csUri, SourceLocation query)
    {
        // Check all owners (not just primary) so linked-file scenarios see every relevant registry.
        var owners = _scopeManager.ResolveOwners(csUri);
        foreach (var project in owners)
        {
            if (!_entries.TryGetValue(project, out var entry)) continue;
            var registry = entry.Provider.Current;
            if (ReferenceEquals(registry, ProjectBindingRegistry.Invalid)) continue;
            foreach (var sd in registry.StepDefinitions)
            {
                if (sd.Implementation?.SourceLocation == null) continue;
                if (BindingLocationMatcher.CoversQuery(sd, query))
                    return true;
            }
        }
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<ProjectOwner>? ResolveUsageSearchScope(DocumentUri csUri)
    {
        var directOwners = _scopeManager.ResolveOwners(csUri);
        if (directOwners.Count == 0)
            return null;

        var expanded = new HashSet<ProjectOwner>(
            directOwners.Select(p => new ProjectOwner(p.ProjectFullName, p.TargetFrameworkMoniker)));

        var filePath = csUri.GetFileSystemPath();
        if (string.IsNullOrEmpty(filePath))
            return expanded;

        var fileBindingIds = CollectFileBindingIds(GetRegistryForUri(csUri), filePath);
        if (fileBindingIds.Count == 0)
            return expanded;

        foreach (var (_, owner, registry) in GetAllRegistries())
        {
            if (expanded.Contains(owner)) continue;
            if (ReferenceEquals(registry, ProjectBindingRegistry.Invalid)) continue;

            var reportsAny = false;
            foreach (var sd in registry.StepDefinitions)
            {
                if (!sd.IsValid) continue;
                var sdSrc = sd.Implementation?.SourceLocation;
                if (sdSrc is null || !PathUtils.IsSamePath(sdSrc.SourceFile, filePath)) continue;
                if (fileBindingIds.Contains(BindingId.For(sd)))
                {
                    reportsAny = true;
                    break;
                }
            }
            if (reportsAny)
                expanded.Add(owner);
        }

        return expanded;
    }

    /// <summary>Collects the <see cref="BindingId"/> of every valid step definition <paramref name="registry"/> reports for <paramref name="filePath"/>.</summary>
    private static HashSet<BindingId> CollectFileBindingIds(ProjectBindingRegistry registry, string filePath)
    {
        var ids = new HashSet<BindingId>();
        if (ReferenceEquals(registry, ProjectBindingRegistry.Invalid))
            return ids;

        foreach (var binding in registry.StepDefinitions)
        {
            if (!binding.IsValid) continue;
            var src = binding.Implementation?.SourceLocation;
            if (src is null || string.IsNullOrEmpty(src.SourceFile)) continue;
            if (!PathUtils.IsSamePath(src.SourceFile, filePath)) continue;

            ids.Add(BindingId.For(binding));
        }
        return ids;
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    /// <summary>Unsubscribes from project-discovery events and disposes every per-project binding registry provider this router owns.</summary>
    public void Dispose()
    {
        _scopeManager.ProjectDiscovered -= OnProjectDiscovered;
        _scopeManager.ProjectRemoved    -= OnProjectRemoved;

        foreach (var (_, (provider, handler)) in _entries.ToArray())
        {
            provider.BindingRegistryChanged -= handler;
            provider.Dispose();
        }
        _entries.Clear();
    }

    // ── Project lifecycle ─────────────────────────────────────────────────────

    private void OnProjectDiscovered(LspReqnrollProject project)
    {
        var provider = new ConnectorBindingRegistryProvider(
            project, _logger, _fileSystem, _telemetryService, _featureFileLookup, _sourceFileProvider,
            _clientOutputLog);

        // Capture project in a named local so the closure below can reference it.
        // Store the delegate so Dispose can unsubscribe by identity.
        EventHandler<bool> handler = (_, isFullReplacement) => OnProviderChanged(project, isFullReplacement);
        provider.BindingRegistryChanged += handler;

        _entries[project] = (provider, handler);

        // Store in the project's property bag so WatchedFilesHandler can reach the
        // provider by output-assembly path without going through this router.
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        _logger.LogVerbose(
            $"[Router] Registered binding provider for '{project.ProjectName}'.");

        // Kick off an initial discovery attempt; no-ops if OutputAssemblyPath is empty.
        provider.TriggerRefresh();
    }

    private void OnProjectRemoved(LspReqnrollProject project)
    {
        if (!_entries.TryRemove(project, out var entry))
            return;

        entry.Provider.BindingRegistryChanged -= entry.Handler;
        entry.Provider.Dispose();

        // Drop every (*, project) match-set entry so stale data does not linger.
        _matchService.InvalidateAllForProject(
            new ProjectOwner(project.ProjectFullName, project.TargetFrameworkMoniker));

        _logger.LogVerbose(
            $"[Router] Removed binding provider for '{project.ProjectName}'.");
    }

    // ── Change notification ───────────────────────────────────────────────────

    private void OnProviderChanged(LspReqnrollProject project, bool isFullReplacement)
    {
        _logger.LogVerbose(
            $"[Router] Binding registry updated for '{project.ProjectName}' " +
            $"(fullReplacement={isFullReplacement}); publishing notification.");

        // OnProviderChanged runs synchronously on whatever call stack raised
        // BindingRegistryChanged — ultimately a textDocument/didChange handler awaiting its way
        // down here. Discarding the Publish Task would not defer it: MediatR's
        // default publisher awaits each handler in turn with no Task.Run in between, so the
        // entire reparse-every-open-feature-file cascade would run inline on that caller's
        // thread. FireAndForget genuinely backgrounds it instead.
        //
        // isFullReplacement selects which of the two registry-change events this run actually
        // was: a connector run publishes Replaced, a Roslyn per-file patch
        // publishes Patched.
        FireAndForgetExtensions.FireAndForget(
            () => isFullReplacement
                ? _mediator.Publish(new BindingRegistryReplacedNotification(project))
                : _mediator.Publish(new BindingRegistryPatchedNotification(project)),
            _logger, nameof(OnProviderChanged));
    }
}
