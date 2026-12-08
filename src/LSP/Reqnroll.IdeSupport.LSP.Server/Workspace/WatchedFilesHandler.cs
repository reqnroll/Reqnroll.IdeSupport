using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Configuration.EditorConfig;
using Reqnroll.IdeSupport.Common.Configuration.Loading;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Features;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Workspace;

/// <summary>
/// Handles <c>workspace/didChangeWatchedFiles</c> notifications.
/// <list type="bullet">
///   <item><term>Configuration file changes (<c>reqnroll.json</c>, <c>specflow.json</c>, <c>App.config</c>, <c>specsync.json</c>, <c>deveroom.json</c>)</term>
///     <description>Reload the owning project's configuration (and, if it changed, publish
///     <see cref="ProjectConfigurationChangedNotification"/>), then trigger binding re-discovery.</description>
///   </item>
///   <item><term>.editorconfig changes</term>
///     <description>Invalidate the EditorConfig parse cache. Nothing else is refreshed: formatting is the
///     only consumer, and it reads the options on each request.</description>
///   </item>
///   <item><term>Output assembly changes (<c>bin/**/*.dll</c>)</term>
///     <description>Trigger binding re-discovery for the project whose output path matches.</description>
///   </item>
///   <item><term>C# source file deletions (<c>*.cs</c>)</term>
///     <description>Remove the deleted file's step definitions from the binding registry so that
///     stale entries do not appear in Find Unused Step Definitions results.</description>
///   </item>
///   <item><term>C# source files created or changed (<c>*.cs</c>)</term>
///     <description>Re-read the ones that are not open, in the background and once per notification, so
///     that a branch switch updates step definitions and hooks without a build. See
///     <see cref="ICSharpBindingDiscoveryService.RefreshClosedFilesAsync"/>.</description>
///   </item>
///   <item><term>Feature files created, changed or deleted (<c>*.feature</c>)</term>
///     <description>Drop the file's match sets for every project and rebuild them from disk, so a
///     deleted file stops counting as a step usage, a re-created one counts again and a changed one
///     is matched with its new text. An open file is left alone: its editor buffer is its text until
///     the client closes it.</description>
///   </item>
/// </list>
/// </summary>
public class WatchedFilesHandler : IDidChangeWatchedFilesHandler
{
    private readonly ILspWorkspaceScopeManager    _scopeManager;
    private readonly IMediator                    _mediator;
    private readonly IIdeSupportLogger              _logger;
    private readonly IEditorConfigOptionsProvider _editorConfigProvider;
    private readonly ICSharpBindingDiscoveryService _csharpDiscoveryService;
    private readonly IDocumentBufferService _documentBufferService;
    private readonly IBindingMatchService _bindingMatchService;
    private readonly IDocumentGenerations _documentGenerations;
    private readonly IFeatureDocumentReparser _reparser;
    private readonly IParseCoordinator _parseCoordinator;
    private readonly IOperationDurationRecorder _recorder;
    private readonly IFileSystemForIDE _fileSystem;

    /// <summary>Initializes a new instance of the <see cref="WatchedFilesHandler"/> class.</summary>
    public WatchedFilesHandler(
        ILspWorkspaceScopeManager scopeManager,
        IMediator mediator,
        IIdeSupportLogger logger,
        IEditorConfigOptionsProvider editorConfigProvider,
        ICSharpBindingDiscoveryService csharpDiscoveryService,
        IDocumentBufferService documentBufferService,
        IBindingMatchService bindingMatchService,
        IDocumentGenerations documentGenerations,
        IFeatureDocumentReparser reparser,
        IParseCoordinator parseCoordinator,
        IOperationDurationRecorder? recorder = null,
        IFileSystemForIDE? fileSystem = null)
    {
        _scopeManager           = scopeManager;
        _mediator               = mediator;
        _logger                 = logger;
        _editorConfigProvider   = editorConfigProvider;
        _csharpDiscoveryService = csharpDiscoveryService;
        _documentBufferService  = documentBufferService;
        _bindingMatchService    = bindingMatchService;
        _documentGenerations    = documentGenerations;
        _reparser               = reparser;
        _parseCoordinator       = parseCoordinator;
        _recorder               = recorder ?? NullOperationDurationRecorder.Instance;
        _fileSystem             = fileSystem ?? new FileSystemForIDE();
    }

    /// <summary>Builds the LSP registration options requesting file-watch notifications for every configuration file the provider loads, <c>.editorconfig</c>, rebuilt output assemblies, and C# source and feature files.</summary>
    public DidChangeWatchedFilesRegistrationOptions GetRegistrationOptions(
        DidChangeWatchedFilesCapability capability,
        ClientCapabilities clientCapabilities)
        => new()
        {
            Watchers = ConfigurationFiles.WatchedFileNames
                .Select(fileName => Watcher("**/" + fileName, WatchKind.Create | WatchKind.Change | WatchKind.Delete))
                .Append(Watcher("**/.editorconfig", WatchKind.Create | WatchKind.Change | WatchKind.Delete))
                // Broad watcher for rebuilt output assemblies.  Narrowed to the specific
                // OutputAssemblyPath per project once a reqnroll/projectLoaded notification
                // has been received and the path is known.
                .Append(Watcher("**/bin/**/*.dll", WatchKind.Create | WatchKind.Change))
                // No Delete: a client reports a deleted source file through its project's file list (or
                // its own watcher). A second report that overtook that one would purge the bindings
                // by which the consumers of a renamed library file are found.
                .Append(Watcher("**/*.cs", WatchKind.Create | WatchKind.Change))
                .Append(Watcher(DocumentGlobPatterns.FeatureFilePattern, WatchKind.Create | WatchKind.Change | WatchKind.Delete))
                .ToArray()
        };

    private static OmniSharp.Extensions.LanguageServer.Protocol.Models.FileSystemWatcher Watcher(
        string globPattern, WatchKind kind)
        => new()
        {
#pragma warning disable CS8601 // GlobPattern implicit conversion from string returns GlobPattern? but value is provably non-null
            GlobPattern = globPattern,
#pragma warning restore CS8601
            Kind = kind
        };

    /// <summary>Handles <c>workspace/didChangeWatchedFiles</c> for watched <c>reqnroll.json</c>, <c>.editorconfig</c>, rebuilt-assembly, C# source and feature file events, invalidating caches and re-running discovery/config reconciliation as appropriate.</summary>
    public async Task<MediatR.Unit> Handle(
        DidChangeWatchedFilesParams request,
        CancellationToken cancellationToken)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.WorkspaceDidChangeWatchedFiles);

        var changedSources = new List<string>();

        foreach (var fileEvent in request.Changes)
        {
            var uri        = fileEvent.Uri;
            var changeType = fileEvent.Type;
            var filePath   = uri.GetFileSystemPath() ?? string.Empty;

            if (IsReqnrollConfig(filePath))
            {
                await HandleConfigChangeAsync(uri, filePath, changeType, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (IsEditorConfig(filePath))
            {
                HandleEditorConfigChange(filePath, changeType);
            }
            else if (IsOutputAssembly(filePath))
            {
                HandleOutputAssemblyChange(filePath, changeType);
            }
            else if (IsCsSource(filePath))
            {
                // A file reported deleted that is on disk was replaced. Removing its bindings would
                // also forget which projects consume them, so it is re-read like a changed one.
                if (changeType == FileChangeType.Deleted && !_fileSystem.File.Exists(filePath))
                {
                    await HandleCsSourceDeletedAsync(uri, filePath, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    changedSources.Add(filePath);
                }
            }
            else if (IsFeatureFile(filePath))
            {
                HandleFeatureFileEvent(filePath, changeType);
            }
        }

        RefreshChangedSources(changedSources);

        return MediatR.Unit.Value;
    }

    // ── reqnroll.json change ──────────────────────────────────────────────────

    private async Task HandleConfigChangeAsync(
        DocumentUri uri,
        string filePath,
        FileChangeType changeType,
        CancellationToken ct)
    {
        var project = _scopeManager.GetProjectForUri(uri);
        if (project is null)
        {
            _logger.LogVerbose(
                $"reqnroll.json event ({changeType}) for {filePath} — no matching project, skipping.");
            return;
        }

        _logger.LogInfo(
            $"reqnroll.json {changeType}: reloading config for project '{project.ProjectName}'");

        var provider = project.GetIdeSupportConfigurationProvider()
            as ProjectScopeIdeSupportConfigurationProvider;
        if (provider is null || provider.Reload())
        {
            await _mediator.Publish(
                new ProjectConfigurationChangedNotification(project), ct)
                .ConfigureAwait(false);
        }
        else
        {
            _logger.LogVerbose(
                $"reqnroll.json {changeType}: configuration of project '{project.ProjectName}' is unchanged.");
        }

        // Asked for even when the configuration compares equal: the connector reads settings the IDE
        // configuration does not hold (bindingAssemblies). Discovery itself does nothing when the
        // assembly and reqnroll.json are as it last read them, so a repeated notice is harmless.
        TriggerBindingDiscovery(project, "config change");
    }

    // ── .editorconfig change ──────────────────────────────────────────────────

    /// <summary>
    /// Evicts the changed file from the EditorConfig parse cache. No configuration reload or feature-file
    /// reparse follows: no project configuration, parse or match reads <c>.editorconfig</c>. Its only
    /// consumers read the options when they need them, and the provider also validates its cache against
    /// the file's last-write time, so this eviction only makes the next read prompt.
    /// </summary>
    private void HandleEditorConfigChange(string filePath, FileChangeType changeType)
    {
        _editorConfigProvider.InvalidateCache(filePath);
        _logger.LogVerbose($".editorconfig {changeType}: {filePath} — parse cache invalidated.");
    }

    // ── Output assembly change ────────────────────────────────────────────────

    private void HandleOutputAssemblyChange(string filePath, FileChangeType changeType)
    {
        var project = _scopeManager.GetProjectByOutputPath(filePath);
        if (project is null)
        {
            // The changed assembly may not belong to any registered Reqnroll project;
            // this is expected for dependency assemblies.
            _logger.LogVerbose(
                $"Output assembly {changeType}: {filePath} — no matching project output path.");
            return;
        }

        _logger.LogVerbose(
            $"Output assembly {changeType}: triggering discovery for '{project.ProjectName}'");
        TriggerBindingDiscovery(project, "output assembly change");
    }

    // ── C# source deletion ────────────────────────────────────────────────────

    private async Task HandleCsSourceDeletedAsync(
        DocumentUri uri,
        string filePath,
        CancellationToken ct)
    {
        _logger.LogInfo($"C# source deleted: removing bindings for '{filePath}'");
        await _csharpDiscoveryService.RemoveFileAsync(uri, ct).ConfigureAwait(false);
    }

    // ── C# source changes ─────────────────────────────────────────────────────

    // In the background: a branch switch changes many files, and notifications queued behind this one
    // would wait for all of them to be parsed.
    private void RefreshChangedSources(IReadOnlyCollection<string> filePaths)
    {
        if (filePaths.Count == 0)
            return;

        _logger.LogVerbose($"{filePaths.Count} C# source file event(s) for created or changed files.");
        // CancellationToken.None: the work outlives this notification.
        FireAndForgetExtensions.FireAndForget(
            () => _csharpDiscoveryService.RefreshClosedFilesAsync(filePaths, CancellationToken.None),
            _logger, nameof(RefreshChangedSources));
    }

    // ── Feature files ─────────────────────────────────────────────────────────

    private void HandleFeatureFileEvent(string filePath, FileChangeType changeType)
    {
        // The spelling the closed-file scans use, so that the generation bumped here is the one they read.
        var uri = DocumentUri.FromFileSystemPath(filePath);
        if (_documentBufferService.TryGet(uri, out _))
        {
            _logger.LogVerbose($"Feature file {changeType}: {filePath} is open; its editor buffer stays in charge.");
            return;
        }

        // A change cannot make a project lose a file, so a file no project owns (a copy a build
        // wrote below bin, say) has nothing to rebuild.
        if (changeType == FileChangeType.Changed && _scopeManager.ResolveOwners(uri).Count == 0)
            return;

        _logger.LogVerbose($"Feature file {changeType}: {filePath} — rebuilding its match sets from disk.");
        // The file's text changed: a scan that read the old text is rejected when it tries to store.
        _documentGenerations.Bump(uri.ToString());
        _bindingMatchService.InvalidateAllForDocument(uri.ToString());
        // Off the notification's dispatch lane, because a branch switch reports many files at once.
        // The rescan stores nothing for a file that is gone, and refreshes the usage code lenses either way.
        _parseCoordinator.Schedule(uri, ct => _reparser.RescanClosedDocumentAsync(uri, ct));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static bool IsReqnrollConfig(string filePath)
        => ConfigurationFiles.IsConfigurationFile(filePath);

    private static bool IsEditorConfig(string filePath)
        => Path.GetFileName(filePath).Equals(
            ".editorconfig", StringComparison.OrdinalIgnoreCase);

    private static bool IsCsSource(string filePath)
        => filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsFeatureFile(string filePath)
        => filePath.EndsWith(".feature", StringComparison.OrdinalIgnoreCase);

    private static bool IsOutputAssembly(string filePath)
        => filePath.IndexOf(
               Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar,
               StringComparison.OrdinalIgnoreCase) >= 0
           && filePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private void TriggerBindingDiscovery(LspReqnrollProject project, string reason)
    {
        if (project.Properties.TryGetValue(
                typeof(ConnectorBindingRegistryProvider), out var obj)
            && obj is ConnectorBindingRegistryProvider provider)
        {
            provider.TriggerRefresh();
        }
        else
        {
            _logger.LogVerbose(
                $"[{project.ProjectName}] No ConnectorBindingRegistryProvider in Properties " +
                $"(reason: {reason}); skipping discovery trigger.");
        }
    }
}
