using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using Reqnroll.IdeSupport.Common.Configuration.EditorConfig;
using Reqnroll.IdeSupport.Common.Configuration.Loading;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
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
///     <description>Reload the owning project's configuration and trigger binding re-discovery.</description>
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
///   <item><term>Feature file creations and deletions (<c>*.feature</c>)</term>
///     <description>Drop the file's match sets for every project and rebuild them from disk, so a
///     deleted file stops counting as a step usage and a re-created one counts again. An open file is
///     left alone: its editor buffer is its text until the client closes it.</description>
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
        IOperationDurationRecorder? recorder = null)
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
    }

    /// <summary>Builds the LSP registration options requesting file-watch notifications for every configuration file the provider loads, <c>.editorconfig</c>, and rebuilt output assemblies.</summary>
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

    /// <summary>Handles <c>workspace/didChangeWatchedFiles</c> for watched <c>reqnroll.json</c>, <c>.editorconfig</c>, and rebuilt-assembly events, invalidating caches and re-running discovery/config reconciliation as appropriate.</summary>
    public async Task<MediatR.Unit> Handle(
        DidChangeWatchedFilesParams request,
        CancellationToken cancellationToken)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.WorkspaceDidChangeWatchedFiles);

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
            else if (IsCsSource(filePath) && changeType == FileChangeType.Deleted)
            {
                await HandleCsSourceDeletedAsync(uri, filePath, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (IsFeatureFile(filePath) && changeType != FileChangeType.Changed)
            {
                HandleFeatureFileCreatedOrDeleted(filePath, changeType);
            }
        }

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
        if (provider is not null && !provider.Reload())
        {
            _logger.LogVerbose(
                $"reqnroll.json {changeType}: configuration of project '{project.ProjectName}' is unchanged.");
            return;
        }

        await _mediator.Publish(
            new ProjectConfigurationChangedNotification(project), ct)
            .ConfigureAwait(false);

        // Config change can affect discovery inputs — trigger a re-run.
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

    // ── Feature file creation / deletion ──────────────────────────────────────

    private void HandleFeatureFileCreatedOrDeleted(string filePath, FileChangeType changeType)
    {
        // The spelling the closed-file scans use, so that the generation bumped here is the one they read.
        var uri = DocumentUri.FromFileSystemPath(filePath);
        if (_documentBufferService.TryGet(uri, out _))
        {
            _logger.LogVerbose($"Feature file {changeType}: {filePath} is open; its editor buffer stays in charge.");
            return;
        }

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
