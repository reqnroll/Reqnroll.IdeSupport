using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;

/// <summary>
/// Drives Roslyn/C# source-level binding discovery when a
/// <c>.cs</c> step-definition file is opened or edited.  Resolves all projects that own the
/// document via the membership index (<see cref="ILspWorkspaceScopeManager.ResolveOwners"/>),
/// parses the supplied source text with <see cref="StepDefinitionFileParser"/> (via
/// <see cref="ProjectBindingRegistry.ReplaceBindings"/>), and patches each owning project's
/// <see cref="ConnectorBindingRegistryProvider"/> so the change is reflected immediately
/// without waiting for a build / connector run. Projects that consume the file's bindings
/// without owning it (a test project referencing a binding class library — see
/// <see cref="BindingSourceConsumers"/>) are patched as well, so their feature files match the
/// live source rather than the stale compiled bindings.
/// </summary>
/// <remarks>
/// Invariant I2 — if the membership index has received a baseline and the file is not in it,
/// the file is <em>excluded</em> from all registries and this method is a no-op for it.
/// This prevents phantom bindings from open-but-excluded files.
/// </remarks>
public sealed class CSharpBindingDiscoveryService : ICSharpBindingDiscoveryService
{
    private readonly ILspWorkspaceScopeManager _scopeManager;
    private readonly IIdeSupportLogger _logger;
    private readonly ICSharpFileTextCache _csharpFileTextCache;
    private readonly ILspTelemetryService? _telemetryService;
    private readonly IProjectTelemetryRelevance? _telemetryRelevance;
    private readonly IFileSystemForIDE _fileSystem;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="CSharpBindingDiscoveryService"/> class.</summary>
    /// <param name="scopeManager">Resolves the projects that own a file.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="csharpFileTextCache">Live text of open <c>.cs</c> buffers.</param>
    /// <param name="telemetryService">Receives the Roslyn <c>Project.Discovery.Executed</c> event.</param>
    /// <param name="telemetryRelevance">
    /// Decides which owners the event may report on. When omitted, every owner counts.
    /// </param>
    /// <param name="fileSystem">Reads the <c>.cs</c> files that are not open.</param>
    public CSharpBindingDiscoveryService(
        ILspWorkspaceScopeManager scopeManager,
        IIdeSupportLogger logger,
        ICSharpFileTextCache csharpFileTextCache,
        ILspTelemetryService? telemetryService = null,
        IProjectTelemetryRelevance? telemetryRelevance = null,
        IFileSystemForIDE? fileSystem = null)
    {
        _fileSystem = fileSystem ?? new FileSystemForIDE();
        _scopeManager = scopeManager;
        _logger = logger;
        _csharpFileTextCache = csharpFileTextCache;
        _telemetryService = telemetryService;
        _telemetryRelevance = telemetryRelevance;
    }

    /// <summary>Resolves the project(s) that own <paramref name="uri"/> via the membership index, re-parses the given source text into each project's binding registry, and emits a discovery telemetry event.</summary>
    public async Task UpdateFromSourceAsync(DocumentUri uri, string text, bool isOpen, CancellationToken cancellationToken)
    {
        // Staleness short-circuit, mirroring GherkinDocumentTaggerService.ParseAsync's
        // version-mismatch guard for the .feature path: IParseCoordinator keeps at most one piece
        // of work waiting per file, but the call that is already running cannot be cancelled, and
        // one that was waiting when the text changed again may still be the one that starts. If
        // the live-text cache no longer holds the exact text this call was scheduled with, a
        // later edit already landed and updated it first, and that later call -- which replaces
        // this one's slot or runs after it -- will do the real (and only relevant) parse.
        // Reparsing this superseded text here would just be a full Roslyn parse + registry patch
        // for a result nothing will ever observe. Every caller of this method updates the cache with its own text before
        // calling in (TextDocumentSyncHandler synchronously, RenamePostApplyCoordinator
        // explicitly), so a mismatch here can only mean a newer write already happened; no cache
        // entry at all (TryGet returns false) means nothing to compare against, so proceed.
        if (_csharpFileTextCache.TryGet(uri, out var currentText) && currentText != text)
        {
            _logger.LogVerbose(
                $"[Roslyn] '{uri}': superseded by a newer edit before this scheduled parse ran; skipping.");
            return;
        }

        var owners = _scopeManager.ResolveOwners(uri);

        if (owners.Count == 0)
        {
            var state = _scopeManager.GetMembershipState(uri);
            if (state == MembershipState.Unowned)
                _logger.LogVerbose(
                    $"[Roslyn] '{uri}' is excluded from all projects (I2); skipping source-level discovery.");
            else
                _logger.LogVerbose(
                    $"[Roslyn] No project owns '{uri}' (state={state}); skipping source-level discovery.");
            return;
        }

        var filePath = uri.GetFileSystemPath();
        if (string.IsNullOrEmpty(filePath))
            return;

        cancellationToken.ThrowIfCancellationRequested();

        var targets = WithConsumers(owners, filePath);

        var appliedToAnyProject = false;
        foreach (var project in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // On a mere didOpen (not an edit), skip the parse+patch once the project's connector
            // has already succeeded at least once *and* the registry already has bindings for this
            // exact file: BindingRegistryChangedHandler.RediscoverCsFilesAsync already covers this
            // exact file (with this exact buffer text, via ICSharpFileTextCache) as part of that
            // reconciliation, so reparsing here repeats that work for zero new information --
            // confirmed live, the same file parsed twice within 7 seconds with nothing having
            // changed in between. HasSuccessfulConnectorRun alone only proves a connector run
            // happened for the *project*, not that *this file* was actually covered by that
            // reconciliation pass -- a didOpen arriving after RediscoverCsFilesAsync took its
            // snapshot (e.g. while the IDE is still restoring tabs) would otherwise never get
            // Roslyn-parsed until the user's first edit. Checking HasAnyBindingFor
            // closes that gap while still skipping the redundant parse for a file that genuinely
            // was already reconciled.
            if (isOpen && HasSuccessfulConnectorRun(project, out var provider) &&
                provider!.Current.HasAnyBindingFor(filePath))
            {
                _logger.LogVerbose(
                    $"[Roslyn] '{uri}' opened but '{project.ProjectName}' already has a successful " +
                    "connector run with bindings for this file; skipping redundant source-level parse.");
                continue;
            }

            await ApplyToProjectAsync(project, filePath, text).ConfigureAwait(false);
            appliedToAnyProject = true;
        }

        if (!appliedToAnyProject)
            return;

        // Telemetry: Roslyn discovery event (membership index / telemetry design §2.3), reported
        // only for the patched projects (owners and their consumers) that use Reqnroll. Each one
        // is re-checked after the patch, so the parse that finds a project's first binding is
        // reported too.
        var reportedProjects = targets
            .Where(p => _telemetryRelevance is null || _telemetryRelevance.Evaluate(p) == ProjectTelemetryState.Yes)
            .ToList();
        if (reportedProjects.Count == 0)
        {
            _logger.LogVerbose(
                $"[Roslyn] '{uri}': no patched project uses Reqnroll; not reporting discovery telemetry.");
            return;
        }

        var triggerContext = isOpen ? "csOpen" : "csEdit";
        var roslynProperties = new Dictionary<string, object?>
        {
            ["DiscoverySource"] = "Roslyn",
            ["TriggerContext"] = triggerContext,
            ["IsFailed"] = false,
            ["ProjectCount"] = reportedProjects.Count,
            ["ProjectTargetFramework"] = reportedProjects[0].TargetFrameworkMonikers,
        };
        // Binding counts so every discovery variant carries them. Taken from the first
        // reported project's registry after the patch, matching how ProjectTargetFramework is chosen above.
        if (reportedProjects[0] is { } firstOwner
            && firstOwner.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var ownerProvider)
            && ownerProvider is ConnectorBindingRegistryProvider { Current: var registry })
        {
            roslynProperties[TelemetryProperties.StepDefinitionCount] = registry.StepDefinitions.Length;
            roslynProperties[TelemetryProperties.HookCount] = registry.Hooks.Length;
        }
        _telemetryService?.SendEvent(TelemetryEvents.ProjectDiscoveryExecuted, roslynProperties);
    }

    /// <summary>Re-parses <paramref name="text"/> directly into <paramref name="project"/>'s binding registry, bypassing membership-index owner resolution.</summary>
    public async Task UpdateFromSourceForProjectAsync(
        LspReqnrollProject project, string filePath, string text, CancellationToken cancellationToken,
        bool notify = true)
    {
        if (string.IsNullOrEmpty(filePath))
            return;

        cancellationToken.ThrowIfCancellationRequested();
        await ApplyToProjectAsync(project, filePath, text, notify).ConfigureAwait(false);
    }

    /// <summary>Clears all step-definition bindings previously discovered for <paramref name="uri"/> from every owning or consuming project's registry, e.g. when the file is deleted.</summary>
    public async Task RemoveFileAsync(DocumentUri uri, CancellationToken cancellationToken)
    {
        var owners = _scopeManager.ResolveOwners(uri);
        if (owners.Count == 0)
        {
            _logger.LogVerbose($"[Roslyn] No project owns '{uri}' for deletion; no binding removal needed.");
            return;
        }

        var filePath = uri.GetFileSystemPath();
        if (string.IsNullOrEmpty(filePath))
            return;

        cancellationToken.ThrowIfCancellationRequested();

        foreach (var project in WithConsumers(owners, filePath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ApplyToProjectAsync(project, filePath, string.Empty).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LspReqnrollProject>> AddFilesToProjectAsync(
        LspReqnrollProject owner, IReadOnlyCollection<string> filePaths,
        IReadOnlyCollection<string> removedFilePaths, CancellationToken cancellationToken)
    {
        if (filePaths.Count == 0)
            return [];

        var libraryConsumers = BindingSourceConsumers.FindForLibrary(_scopeManager, owner, removedFilePaths);
        var updatedConsumers = new List<LspReqnrollProject>();

        foreach (var filePath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetSourceText(filePath, out var text))
                continue;

            foreach (var project in WithConsumers([owner], filePath).Union(libraryConsumers))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // notify: false -- the caller reconciles every updated project once, after all
                    // files are discovered, instead of once per file and project.
                    await ApplyToProjectAsync(project, filePath, text, notify: false).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        $"[Roslyn] Failed to discover bindings in '{filePath}' for project " +
                        $"'{project.ProjectName}': {ex.Message}");
                    continue;
                }

                if (!ReferenceEquals(project, owner) && !updatedConsumers.Contains(project))
                    updatedConsumers.Add(project);
            }
        }

        return updatedConsumers;
    }

    /// <inheritdoc/>
    public async Task RefreshClosedFilesAsync(
        IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changed = new List<ConnectorBindingRegistryProvider>();
            foreach (var (filePath, projects) in ResolveRefreshTargets(filePaths))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryGetSourceText(filePath, out var text))
                    continue;

                foreach (var project in projects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
                        || obj is not ConnectorBindingRegistryProvider provider)
                        continue;

                    var hadBindings = provider.Current.HasAnyBindingFor(filePath);
                    try
                    {
                        // notify: false -- each changed project is announced once, below.
                        await ApplyToProjectAsync(project, filePath, text, notify: false).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(
                            $"[Roslyn] Failed to re-read '{filePath}' for project " +
                            $"'{project.ProjectName}': {ex.Message}");
                        continue;
                    }

                    // A binding that only moved matters too: the match results carry its location.
                    // So no comparison of expressions here, unlike for an edit.
                    if ((hadBindings || provider.Current.HasAnyBindingFor(filePath)) && !changed.Contains(provider))
                        changed.Add(provider);
                }
            }

            foreach (var provider in changed)
                provider.NotifyPatched();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// The files of <paramref name="filePaths"/> to re-read, each with the projects to patch. Resolved
    /// for all files before any registry is patched, because consumers are recognised by the bindings
    /// their registries hold.
    /// </summary>
    private List<(string FilePath, IReadOnlyList<LspReqnrollProject> Projects)> ResolveRefreshTargets(
        IReadOnlyCollection<string> filePaths)
    {
        var openFiles = _csharpFileTextCache.All
            .Select(entry => FileKey.FromPath(entry.Uri.GetFileSystemPath()))
            .ToHashSet();
        var libraryConsumers = new Dictionary<LspReqnrollProject, IReadOnlyList<LspReqnrollProject>>();
        var targets = new List<(string, IReadOnlyList<LspReqnrollProject>)>();

        foreach (var filePath in filePaths.DistinctBy(FileKey.FromPath))
        {
            if (string.IsNullOrEmpty(filePath)
                || filePath.EndsWith(".feature.cs", StringComparison.OrdinalIgnoreCase)
                || openFiles.Contains(FileKey.FromPath(filePath)))
                continue;

            // A build writes many files below bin and obj, so this has to stay cheap.
            var owners = _scopeManager.ResolveOwners(DocumentUri.FromFileSystemPath(filePath))
                .Where(project => !IsBuildOutput(filePath, project))
                .ToList();
            if (owners.Count == 0)
                continue;

            // A file that had no bindings so far shows no consumer by itself, so the consumers of
            // the owning library are added.
            var consumersOfOwners = owners.SelectMany(owner =>
            {
                if (!libraryConsumers.TryGetValue(owner, out var consumers))
                    libraryConsumers[owner] = consumers = BindingSourceConsumers.FindForLibrary(_scopeManager, owner, []);
                return consumers;
            });

            targets.Add((filePath, WithConsumers(owners, filePath).Union(consumersOfOwners).ToList()));
        }

        return targets;
    }

    private static bool IsBuildOutput(string filePath, LspReqnrollProject project)
        => !string.IsNullOrEmpty(project.ProjectFolder)
           && (PathUtils.IsUnderFolder(filePath, Path.Combine(project.ProjectFolder, "bin"))
               || PathUtils.IsUnderFolder(filePath, Path.Combine(project.ProjectFolder, "obj")));

    /// <inheritdoc/>
    public async Task<IReadOnlyList<LspReqnrollProject>> RemoveFilesFromProjectAsync(
        LspReqnrollProject owner, IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken)
    {
        List<LspReqnrollProject>? purgedConsumers = null;
        foreach (var filePath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(filePath))
                continue;

            // Consumers are found by the bindings their registries hold for this file, so they
            // are resolved before the purge removes those bindings.
            foreach (var project in WithConsumers([owner], filePath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // notify: false -- the caller reconciles every purged project once, after all
                    // files are purged, instead of once per file and project.
                    await ApplyToProjectAsync(project, filePath, string.Empty, notify: false).ConfigureAwait(false);
                    _logger.LogInfo(
                        $"[Roslyn] Removed bindings for deleted file '{Path.GetFileName(filePath)}' " +
                        $"from project '{project.ProjectName}'.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        $"[Roslyn] Failed to remove bindings for '{filePath}' from project " +
                        $"'{project.ProjectName}': {ex.Message}");
                    continue;
                }

                if (!ReferenceEquals(project, owner) && !(purgedConsumers?.Contains(project) ?? false))
                    (purgedConsumers ??= []).Add(project);
            }
        }

        return purgedConsumers ?? (IReadOnlyList<LspReqnrollProject>)[];
    }

    /// <summary>
    /// The current text of <paramref name="filePath"/>: its open buffer when it has one, otherwise
    /// the file on disk. False when there is neither, or the file cannot be read.
    /// </summary>
    private bool TryGetSourceText(string filePath, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrEmpty(filePath))
            return false;

        // Looked up per file, just before it is applied, so that typing during a large delta is not
        // overwritten with older text. Matched by file rather than by URI spelling.
        var file = FileKey.FromPath(filePath);
        var openBuffer = _csharpFileTextCache.All
            .FirstOrDefault(entry => FileKey.FromPath(entry.Uri.GetFileSystemPath()) == file);
        if (openBuffer is not null)
        {
            text = openBuffer.Text;
            return true;
        }

        try
        {
            if (!_fileSystem.File.Exists(filePath))
            {
                _logger.LogVerbose($"[Roslyn] '{filePath}' is not on disk; nothing to discover.");
                return false;
            }

            text = _fileSystem.File.ReadAllText(filePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[Roslyn] Could not read '{filePath}': {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Returns <paramref name="owners"/> followed by every project that consumes
    /// <paramref name="filePath"/>'s bindings without owning the file. Consumers are resolved
    /// before any patch is applied, so the set reflects the registries as they were before
    /// this edit.
    /// </summary>
    private IReadOnlyList<LspReqnrollProject> WithConsumers(
        IReadOnlyCollection<LspReqnrollProject> owners, string filePath)
    {
        var consumers = BindingSourceConsumers.Find(_scopeManager, filePath, owners);
        if (consumers.Count == 0)
            return owners.ToList();

        _logger.LogVerbose(
            $"[Roslyn] '{Path.GetFileName(filePath)}' is also consumed by " +
            $"{string.Join(", ", consumers.Select(p => $"'{p.ProjectName}'"))}; patching those registries too.");
        return [.. owners, .. consumers];
    }

    /// <summary>True when <paramref name="project"/> has a connector provider that has already completed a successful discovery run. See <see cref="ConnectorBindingRegistryProvider.HasSuccessfulConnectorRun"/>'s remarks. When true, <paramref name="provider"/> is the provider found, so callers can inspect its current registry.</summary>
    private static bool HasSuccessfulConnectorRun(LspReqnrollProject project, out ConnectorBindingRegistryProvider? provider)
    {
        if (project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
            && obj is ConnectorBindingRegistryProvider candidate
            && candidate.HasSuccessfulConnectorRun)
        {
            provider = candidate;
            return true;
        }

        provider = null;
        return false;
    }

    /// <summary>
    /// Parses <paramref name="text"/> and replaces <paramref name="filePath"/>'s entries in
    /// <paramref name="project"/>'s binding registry. Shared by the index-driven
    /// (<see cref="UpdateFromSourceAsync"/>) and index-bypassing
    /// (<see cref="UpdateFromSourceForProjectAsync"/>) entry points.
    /// </summary>
    private async Task ApplyToProjectAsync(LspReqnrollProject project, string filePath, string text, bool notify = true)
    {
        if (!project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
            || obj is not ConnectorBindingRegistryProvider provider)
        {
            _logger.LogVerbose(
                $"[Roslyn] Project '{project.ProjectName}' has no binding provider yet; skipping.");
            return;
        }

        var previousCount = provider.Current.StepDefinitions.Length;
        var file = FileDetails.FromPath(filePath).WithCSharpContent(text);
        await provider.ApplyRoslynFileUpdateAsync(file, notify).ConfigureAwait(false);
        var newCount = provider.Current.StepDefinitions.Length;
        var delta = newCount - previousCount;
        var deltaStr = delta == 0 ? "no change" : (delta > 0 ? $"+{delta}" : delta.ToString());

        _logger.LogInfo(
            $"[Roslyn] Re-discovered bindings for '{Path.GetFileName(filePath)}' " +
            $"in project '{project.ProjectName}': {newCount} step definition(s) ({deltaStr}).");
    }
}
