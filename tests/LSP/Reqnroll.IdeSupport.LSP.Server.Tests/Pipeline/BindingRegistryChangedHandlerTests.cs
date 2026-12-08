using System.Diagnostics;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Pipeline;

/// <summary>
/// Tests for <see cref="BindingRegistryChangedHandler"/>.
/// Verifies that closed-file scanning uses the membership index (I1) when a baseline has
/// been received and falls back to folder-glob otherwise, and that open-file reparsing
/// uses index ownership rather than folder-prefix when a baseline exists.
/// </summary>
public class BindingRegistryChangedHandlerTests : IDisposable
{
    private readonly IDocumentBufferService       _bufferService = Substitute.For<IDocumentBufferService>();
    private readonly ICSharpFileTextCache         _csharpFileTextCache = new CSharpFileTextCache();
    private readonly IGherkinDocumentTaggerService _taggerService = Substitute.For<IGherkinDocumentTaggerService>();
    private readonly ILspWorkspaceScopeManager    _scopeManager  = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly ILanguageServerFacade        _languageServer = Substitute.For<ILanguageServerFacade>();
    private readonly ClientIdeContext             _clientIde     = new("visualstudio");
    private readonly IFeatureDocumentReparser     _reparser      = Substitute.For<IFeatureDocumentReparser>();
    private readonly ICSharpBindingDiscoveryService _csharpDiscovery = Substitute.For<ICSharpBindingDiscoveryService>();
    private readonly IFeatureRescanDebouncer      _rescanDebouncer = Substitute.For<IFeatureRescanDebouncer>();
    // Real implementation, not a mock: ReparseOpenFilesAsync now schedules each buffer's reparse
    // through this instead of awaiting it inline, so tests need it to actually run.
    private readonly IParseCoordinator     _parseCoordinator = new ParseCoordinator(Substitute.For<IIdeSupportLogger>());
    private readonly IIdeSupportLogger              _logger        = Substitute.For<IIdeSupportLogger>();
    private readonly IFileSystemForIDE            _fileSystem    = new FileSystemForIDE();
    private readonly IDocumentGenerations         _documentGenerations = new DocumentGenerations();
    private readonly ICSharpDiagnosticsPublisher  _diagnosticsPublisher = Substitute.For<ICSharpDiagnosticsPublisher>();

    private readonly IIdeSupportLogger _ideLogger = Substitute.For<IIdeSupportLogger>();
    private readonly LspIdeScope     _ideScope;

    // Two on-disk roots — project folder and linked/external folder.
    private readonly string _projectFolder;
    private readonly string _externalFolder;
    private readonly LspReqnrollProject _project;

    public BindingRegistryChangedHandlerTests()
    {
        _ideScope      = new LspIdeScope(_ideLogger);
        _projectFolder = Path.Combine(Path.GetTempPath(), "BRCHTests_" + Guid.NewGuid().ToString("N"));
        _externalFolder = Path.Combine(Path.GetTempPath(), "BRCHTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_projectFolder);
        Directory.CreateDirectory(_externalFolder);

        _project = DiscoveryTestSupport.MakeProject(_ideScope, _projectFolder);

        // Default: all buffers are empty (no open files).
        _bufferService.All.Returns(Enumerable.Empty<DocumentBuffer>());

        // ScanClosedFileAsync must return a completed Task (NSubstitute default for Task
        // void is already CompletedTask, but be explicit here for clarity).
        _taggerService.ScanClosedFileAsync(
                Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>())
            .Returns(Task.CompletedTask);
        // ParseAsync: NSubstitute returns Task.FromResult(null) by default — that is fine
        // since the handler discards the return value.

        // Default: neither discovering added files nor purging removed ones affects a consuming project.
        _csharpDiscovery
            .AddFilesToProjectAsync(
                Arg.Any<LspReqnrollProject>(), Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<LspReqnrollProject>>([]));
        _csharpDiscovery
            .RemoveFilesFromProjectAsync(
                Arg.Any<LspReqnrollProject>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<LspReqnrollProject>>([]));
    }

    public void Dispose()
    {
        _project.Dispose();
        // LspIdeScope is not IDisposable; no cleanup needed.
        try { if (Directory.Exists(_projectFolder))  Directory.Delete(_projectFolder,  recursive: true); } catch (Exception ex) { Debug.WriteLine($"BindingRegistryChangedHandlerTests: failed to clean up {_projectFolder}: {ex.Message}"); }
        try { if (Directory.Exists(_externalFolder)) Directory.Delete(_externalFolder, recursive: true); } catch (Exception ex) { Debug.WriteLine($"BindingRegistryChangedHandlerTests: failed to clean up {_externalFolder}: {ex.Message}"); }
    }

    private BindingRegistryChangedHandler CreateSut()
        => CreateSut(_clientIde);

    private BindingRegistryChangedHandler CreateSut(ClientIdeContext clientIde)
        => new(_csharpFileTextCache, _scopeManager, _languageServer, clientIde, _csharpDiscovery,
            new ProjectFeatureFileReconciler(
                _bufferService, _taggerService, _scopeManager, _languageServer, clientIde, _reparser,
                _rescanDebouncer, _parseCoordinator, _logger, _fileSystem, _documentGenerations,
                Substitute.For<Reqnroll.IdeSupport.LSP.Core.Matching.IBindingMatchService>()),
            _logger, _fileSystem, _diagnosticsPublisher);

    // ── Closed-file scanning — index-driven (baseline received) ───────────────

    [Fact]
    public async Task ScanAllFeatureFiles_uses_indexed_files_when_baseline_received()
    {
        var f1 = Path.Combine(_projectFolder,  "A.feature");
        var f2 = Path.Combine(_externalFolder, "Linked.feature");
        File.WriteAllText(f1, "Feature: A\n");
        File.WriteAllText(f2, "Feature: Linked\n");

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { f1, f2 });

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f1)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f2)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    [Fact]
    public async Task Membership_baseline_scans_the_indexed_closed_files_like_a_replacement()
    {
        // A baseline is not a registry change, but everything derived before it used incomplete
        // ownership, so it gets the same full reconcile: the closed files now come from the index.
        var f1 = Path.Combine(_projectFolder,  "A.feature");
        var f2 = Path.Combine(_externalFolder, "Linked.feature");
        File.WriteAllText(f1, "Feature: A\n");
        File.WriteAllText(f2, "Feature: Linked\n");

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { f1, f2 });

        await CreateSut().Handle(
            new ProjectMembershipBaselineReceivedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f1)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f2)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    [Fact]
    public async Task ScanAllFeatureFiles_passes_each_files_current_content_generation()
    {
        var f1 = Path.Combine(_projectFolder, "A.feature");
        File.WriteAllText(f1, "Feature: A\n");
        var uri = DocumentUri.FromFileSystemPath(f1);
        _documentGenerations.Bump(uri.ToString());
        _documentGenerations.Bump(uri.ToString());

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { f1 });

        await CreateSut().Handle(new BindingRegistryReplacedNotification(_project), CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f1)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), 2);
    }

    [Fact]
    public async Task ScanAllFeatureFiles_includes_linked_feature_outside_project_folder()
    {
        // Only a linked file — inside _externalFolder, outside _projectFolder.
        var linked = Path.Combine(_externalFolder, "External.feature");
        File.WriteAllText(linked, "Feature: External\n");

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { linked });

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, linked)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    [Fact]
    public async Task ScanAllFeatureFiles_excludes_project_folder_feature_not_in_index()
    {
        // Index contains only f1; f2 is in the project folder but NOT in the index.
        var f1 = Path.Combine(_projectFolder, "Included.feature");
        var f2 = Path.Combine(_projectFolder, "Excluded.feature");
        File.WriteAllText(f1, "Feature: Included\n");
        File.WriteAllText(f2, "Feature: Excluded\n");

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { f1 }); // f2 absent

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f1)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        await _taggerService.DidNotReceive().ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, f2)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    // ── Closed-file scan bound ───────────────────────────────────

    [Fact]
    public async Task ScanAllFeatureFiles_caps_at_the_configured_file_limit_and_logs_a_warning()
    {
        // One more file than the cap allows -- confirms the cap is exclusive (exactly N
        // scanned, not N-1 or unbounded) without needing a workspace anywhere near real
        // stress-corpus size to prove it.
        var cap = ProjectFeatureFileReconciler.MaxClosedFeatureFilesPerScan;
        var paths = new List<string>(cap + 1);
        for (var i = 0; i < cap + 1; i++)
        {
            var path = Path.Combine(_projectFolder, $"F{i}.feature");
            File.WriteAllText(path, $"Feature: F{i}\n");
            paths.Add(path);
        }

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(paths);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(cap).ScanClosedFileAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        // LogWarning is an extension method over ILogger.Log(LogMessage) -- not itself
        // substitutable -- so the assertion goes through the underlying interface member.
        _logger.Received(1).Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Warning &&
            m.Message.Contains("exceeding") &&
            m.Message.Contains(cap.ToString())));
    }

    [Fact]
    public async Task ScanAllFeatureFiles_stops_gracefully_when_the_token_is_already_cancelled()
    {
        // Cancellation must break out of just the closed-file scan, not throw: a throw would
        // unwind the whole Handle call and skip the open-file reparse and code-lens refresh
        // below it. This way the rest of
        // Handle still runs regardless of whether the scan finished, was capped, or was
        // cancelled -- open files matter more to the user than a closed-file usage-count refresh.
        var f = Path.Combine(_projectFolder, "A.feature");
        File.WriteAllText(f, "Feature: A\n");
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { f });

        var act = async () => await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            new CancellationToken(canceled: true));

        await act.Should().NotThrowAsync();
        await _taggerService.DidNotReceive().ScanClosedFileAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        _languageServer.Received(1).SendNotification(
            "reqnroll/refreshCodeLens", Arg.Any<RefreshCodeLensParams>());
    }

    // ── Closed-file scanning — folder-glob fallback (no baseline) ────────────

    [Fact]
    public async Task ScanAllFeatureFiles_falls_back_to_folder_glob_when_no_baseline()
    {
        var featureFile = Path.Combine(_projectFolder, "Glob.feature");
        File.WriteAllText(featureFile, "Feature: Glob\n");

        _scopeManager.HasBaselineForProject(_project).Returns(false);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, featureFile)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    [Fact]
    public async Task ScanAllFeatureFiles_glob_fallback_returns_early_when_folder_does_not_exist()
    {
        var project = DiscoveryTestSupport.MakeProject(
            _ideScope,
            Path.Combine(Path.GetTempPath(), "does_not_exist_" + Guid.NewGuid().ToString("N")));
        _scopeManager.HasBaselineForProject(project).Returns(false);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(project),
            CancellationToken.None);

        await _taggerService.DidNotReceive().ScanClosedFileAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());

        project.Dispose();
    }

    // ── Open-file skip during closed-file scan ────────────────────────────────

    [Fact]
    public async Task ScanAllFeatureFiles_skips_already_open_feature_files()
    {
        var featureFile = Path.Combine(_projectFolder, "Open.feature");
        File.WriteAllText(featureFile, "Feature: Open\n");

        var openUri = DocumentUri.FromFileSystemPath(featureFile);
        _bufferService.All.Returns(new[] { new DocumentBuffer(openUri, 1, "Feature: Open\n") });

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { featureFile });

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        // Already open → ScanClosedFileAsync must NOT be called.
        await _taggerService.DidNotReceive().ScanClosedFileAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
    }

    // ── Open-file reparsing ───────────────────────────────────────────────────

    [Fact]
    public async Task ReparseOpenFiles_uses_index_ownership_when_baseline_received()
    {
        var ownedUri   = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Owned.feature"));
        var foreignUri = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Foreign.feature"));

        _bufferService.All.Returns(new[]
        {
            new DocumentBuffer(ownedUri,   1, "Feature: Owned\n"),
            new DocumentBuffer(foreignUri, 1, "Feature: Foreign\n")
        });

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(ownedUri).Returns(new[] { _project });
        _scopeManager.GetProjectsForUri(foreignUri).Returns(Array.Empty<LspReqnrollProject>());

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        // ReparseOpenFilesAsync now schedules each buffer's reparse through
        // IParseCoordinator instead of awaiting it inline.
        await _parseCoordinator.WaitForReadyAsync(ownedUri, CancellationToken.None);
        await _reparser.Received(1).ReparseIfOpenAsync(ownedUri, Arg.Any<CancellationToken>());
        await _reparser.DidNotReceive().ReparseIfOpenAsync(foreignUri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReparseOpenFiles_skips_a_linked_file_whose_primary_owner_is_another_project()
    {
        // A feature file linked into a second project is owned by both, but an open
        // document's match set is computed against — and stored under — its PRIMARY owner only, so
        // the linking project's registry change must not drive a second, identical reparse.
        var linkedUri = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Linked.feature"));
        var linkingProject = DiscoveryTestSupport.MakeProject(_ideScope, _externalFolder);

        _bufferService.All.Returns(new[] { new DocumentBuffer(linkedUri, 1, "Feature: Linked\n") });

        _scopeManager.HasBaselineForProject(linkingProject).Returns(true);
        _scopeManager.GetProjectsForUri(linkedUri).Returns(new[] { _project, linkingProject });
        _scopeManager.ResolvePrimaryOwner(linkedUri).Returns(_project);

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(linkingProject),
            CancellationToken.None);

        await _parseCoordinator.WaitForReadyAsync(linkedUri, CancellationToken.None);
        await _taggerService.DidNotReceive().ParseAsync(linkedUri, Arg.Any<int?>());
    }

    [Fact]
    public async Task ReparseOpenFiles_still_reparses_a_linked_file_for_its_primary_owner()
    {
        var linkedUri = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Linked.feature"));
        var linkingProject = DiscoveryTestSupport.MakeProject(_ideScope, _externalFolder);

        _bufferService.All.Returns(new[] { new DocumentBuffer(linkedUri, 1, "Feature: Linked\n") });

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(linkedUri).Returns(new[] { _project, linkingProject });
        _scopeManager.ResolvePrimaryOwner(linkedUri).Returns(_project);

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        await _parseCoordinator.WaitForReadyAsync(linkedUri, CancellationToken.None);
        await _reparser.Received(1).ReparseIfOpenAsync(linkedUri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReparseOpenFiles_uses_folder_prefix_when_no_baseline()
    {
        var inFolderUri  = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder,  "Inside.feature"));
        var outsideUri   = DocumentUri.FromFileSystemPath(Path.Combine(_externalFolder, "Outside.feature"));

        _bufferService.All.Returns(new[]
        {
            new DocumentBuffer(inFolderUri, 1, "Feature: Inside\n"),
            new DocumentBuffer(outsideUri,  1, "Feature: Outside\n")
        });

        _scopeManager.HasBaselineForProject(_project).Returns(false);

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        await _parseCoordinator.WaitForReadyAsync(inFolderUri, CancellationToken.None);
        await _reparser.Received(1).ReparseIfOpenAsync(inFolderUri, Arg.Any<CancellationToken>());
        await _reparser.DidNotReceive().ReparseIfOpenAsync(outsideUri, Arg.Any<CancellationToken>());
    }

    // ── IsFullReplacement = false does not trigger closed-file scan ───────────

    [Fact]
    public async Task Handle_incremental_does_not_trigger_ScanAllFeatureFiles()
    {
        // IsFullReplacement = false → only open files are reparsed, no closed-file scan.
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        await _taggerService.DidNotReceive().ScanClosedFileAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        _scopeManager.DidNotReceive().GetIndexedFeatureFiles(Arg.Any<LspReqnrollProject>());
    }

    // ── workspace/codeLens/refresh — correct client guard ─────────────────────

    [Fact]
    public async Task Handle_fullReplacement_sends_codeLens_refresh_for_non_vs_client()
    {
        var nonVsIde = new ClientIdeContext("vscode");
        var sut = CreateSut(nonVsIde);

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await sut.Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        _languageServer.Client.Received(1).SendRequest("workspace/codeLens/refresh");
    }

    [Fact]
    public async Task Handle_fullReplacement_does_not_send_codeLens_refresh_for_vs_client()
    {
        // _clientIde is constructed with "visualstudio" in the test fixture
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        _languageServer.Client.DidNotReceive().SendRequest("workspace/codeLens/refresh");
    }

    [Fact]
    public async Task Handle_incremental_does_not_send_codeLens_refresh_even_for_non_vs_client()
    {
        var nonVsIde = new ClientIdeContext("vscode");
        var sut = CreateSut(nonVsIde);

        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await sut.Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        _languageServer.Client.DidNotReceive().SendRequest("workspace/codeLens/refresh");
    }

    // ── Debounced rescan on incremental (Roslyn) changes ──────────────────────
    //
    // ConnectorBindingRegistryProvider only publishes an incremental (IsFullReplacement: false)
    // notification when a binding's matched expression actually changed -- see
    // ConnectorBindingRegistryProviderTests.ApplyRoslynFileUpdate_does_not_raise_event_when_only_a_method_body_changes.
    // So the handler doesn't need to re-check that here: any incremental notification it
    // receives should schedule a debounced rescan.

    [Fact]
    public async Task Handle_incremental_schedules_a_debounced_rescan()
    {
        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        _rescanDebouncer.Received(1).ScheduleRescan(
            _project, Arg.Any<Func<CancellationToken, Task>>());
    }

    [Fact]
    public async Task Handle_fullReplacement_does_not_schedule_a_debounced_rescan()
    {
        // Full replacement already runs ScanAllFeatureFilesAsync synchronously and
        // unconditionally; the debounced path is only for incremental Roslyn patches.
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        _rescanDebouncer.DidNotReceiveWithAnyArgs().ScheduleRescan(default!, default!);
    }

    [Fact]
    public async Task Handle_incremental_debounced_action_rescans_and_refreshes_codeLens()
    {
        var nonVsIde = new ClientIdeContext("vscode");
        var sut = CreateSut(nonVsIde);

        var featureFile = Path.Combine(_projectFolder, "A.feature");
        File.WriteAllText(featureFile, "Feature: A\n");
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { featureFile });

        Func<CancellationToken, Task>? capturedRescan = null;
        _rescanDebouncer
            .When(d => d.ScheduleRescan(_project, Arg.Any<Func<CancellationToken, Task>>()))
            .Do(ci => capturedRescan = ci.Arg<Func<CancellationToken, Task>>());

        await sut.Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        capturedRescan.Should().NotBeNull();
        await capturedRescan!(CancellationToken.None);

        await _taggerService.Received(1).ScanClosedFileAsync(
            Arg.Is<DocumentUri>(u => FilePathMatches(u, featureFile)), Arg.Any<string>(), Arg.Any<LspReqnrollProject>(), Arg.Any<long>());
        _languageServer.Client.Received(1).SendRequest("workspace/codeLens/refresh");
    }

    // ── .cs rediscovery after full replacement (stale-DLL reconciliation) ─────

    [Fact]
    public async Task Rediscover_reconciles_closed_cs_file_edited_since_build()
    {
        // Assembly built an hour ago; Steps.cs saved just now (edited but not rebuilt) — the
        // exact "edit, save, restart VS" scenario where the compiled binding is stale.
        var buildTime = DateTime.UtcNow.AddHours(-1);
        var project   = MakeProjectWithBuiltAssembly(buildTime);

        var stepsPath = WriteCsFile("Steps.cs", "// renamed step", DateTime.UtcNow);

        IndexBindingFiles(project, stepsPath);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(project),
            CancellationToken.None);

        // notify: false -- Handle's own ReparseOpenFilesAsync already reparses and notifies
        // unconditionally once RediscoverCsFilesAsync returns.
        await _csharpDiscovery.Received(1).UpdateFromSourceForProjectAsync(
            project,
            Arg.Is<string>(p => PathEq(p, stepsPath)),
            Arg.Is<string>(t => t.Contains("renamed step")),
            Arg.Any<CancellationToken>(),
            notify: false);

        project.Dispose();
    }

    [Fact]
    public async Task Rediscover_skips_closed_cs_file_unchanged_since_build()
    {
        // Steps.cs is older than the assembly → the DLL faithfully represents it → skip.
        var buildTime = DateTime.UtcNow.AddHours(-1);
        var project   = MakeProjectWithBuiltAssembly(buildTime);

        var stepsPath = WriteCsFile("Steps.cs", "// in sync with DLL", DateTime.UtcNow.AddHours(-2));

        IndexBindingFiles(project, stepsPath);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(project),
            CancellationToken.None);

        await _csharpDiscovery.DidNotReceive().UpdateFromSourceForProjectAsync(
            Arg.Any<LspReqnrollProject>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        project.Dispose();
    }

    [Fact]
    public async Task Rediscover_reconciles_open_dirty_cs_buffer_regardless_of_timestamp()
    {
        // Disk copy is older than the build, but the open buffer has unsaved edits that the DLL
        // can never reflect → must reconcile using the buffer text, not the disk text.
        var buildTime = DateTime.UtcNow.AddHours(-1);
        var project   = MakeProjectWithBuiltAssembly(buildTime);

        var openPath = WriteCsFile("OpenSteps.cs", "// stale disk text", DateTime.UtcNow.AddHours(-2));
        var openUri  = DocumentUri.FromFileSystemPath(openPath);
        // .cs files are never tracked in IDocumentBufferService (Gherkin-only, by design) — the
        // live/unsaved text for an open .cs file comes from ICSharpFileTextCache instead.
        _csharpFileTextCache.Update(openUri, "// unsaved buffer edit");

        IndexBindingFiles(project, openPath);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(project),
            CancellationToken.None);

        // Reconciled exactly once, with the BUFFER text — not the on-disk text. notify: false --
        // Handle's own ReparseOpenFilesAsync already reparses and notifies unconditionally once
        // RediscoverCsFilesAsync returns.
        await _csharpDiscovery.Received(1).UpdateFromSourceForProjectAsync(
            project,
            Arg.Is<string>(p => PathEq(p, openPath)),
            Arg.Is<string>(t => t.Contains("unsaved buffer edit")),
            Arg.Any<CancellationToken>(),
            notify: false);
        await _csharpDiscovery.DidNotReceive().UpdateFromSourceForProjectAsync(
            project, Arg.Any<string>(), Arg.Is<string>(t => t.Contains("stale disk text")), Arg.Any<CancellationToken>());

        project.Dispose();
    }

    [Fact]
    public async Task Rediscover_ignores_an_open_cs_buffer_owned_by_a_different_project()
    {
        // Regression: ownership must come from the membership index (ResolveOwners), not a
        // folder-prefix check. A sibling project folder whose name extends this project's folder
        // name (e.g. "Minimalnet481" vs "Minimal") must never have its open buffers reconciled
        // into this project's registry just because the path happens to start with this folder.
        var buildTime = DateTime.UtcNow.AddHours(-1);
        var project    = MakeProjectWithBuiltAssembly(buildTime);
        var otherProject = DiscoveryTestSupport.MakeProject(
            _ideScope, _projectFolder + "net481", outputAssemblyPath: null);

        var openPath = WriteCsFile("OpenSteps.cs", "// stale disk text", DateTime.UtcNow.AddHours(-2));
        var openUri  = DocumentUri.FromFileSystemPath(openPath);
        _csharpFileTextCache.Update(openUri, "// unsaved buffer edit");

        // The buffer is indexed as owned by the OTHER project, not this one.
        IndexBindingFiles(otherProject, openPath);
        _scopeManager.HasBaselineForProject(project).Returns(true);
        _scopeManager.GetBindingFilePathsForProject(project).Returns(Array.Empty<string>());
        _scopeManager.GetIndexedFeatureFiles(project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(project),
            CancellationToken.None);

        await _csharpDiscovery.DidNotReceive().UpdateFromSourceForProjectAsync(
            project, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        project.Dispose();
        otherProject.Dispose();
    }

    [Fact]
    public async Task Rediscover_skips_closed_files_when_project_not_built()
    {
        // No output assembly exists → nothing compiled can be stale → closed files are not read.
        // (_project's default OutputAssemblyPath points at a file that was never created.)
        var stepsPath = WriteCsFile("Steps.cs", "// newer than nothing", DateTime.UtcNow);

        IndexBindingFiles(_project, stepsPath);

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        await _csharpDiscovery.DidNotReceive().UpdateFromSourceForProjectAsync(
            Arg.Any<LspReqnrollProject>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rediscover_does_not_run_on_incremental_change()
    {
        var buildTime = DateTime.UtcNow.AddHours(-1);
        var project   = MakeProjectWithBuiltAssembly(buildTime);
        var stepsPath = WriteCsFile("Steps.cs", "// edited", DateTime.UtcNow);
        IndexBindingFiles(project, stepsPath);

        // IsFullReplacement = false → no stale-DLL reconciliation (it's a live Roslyn patch path).
        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(project),
            CancellationToken.None);

        await _csharpDiscovery.DidNotReceive().UpdateFromSourceForProjectAsync(
            Arg.Any<LspReqnrollProject>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        project.Dispose();
    }

    // ── Removed-binding-file cleanup ──────────────────────────────

    [Fact]
    public async Task Handle_removes_bindings_for_deleted_binding_file()
    {
        var deletedPath = Path.Combine(_projectFolder, "DeletedSteps.cs");
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { RemovedBindingPaths = new[] { deletedPath } },
            CancellationToken.None);

        await _csharpDiscovery.Received(1).RemoveFilesFromProjectAsync(
            _project,
            Arg.Is<IReadOnlyCollection<string>>(paths => paths.Count == 1 && PathEq(paths.First(), deletedPath)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_with_empty_removed_paths_is_a_safe_no_op()
    {
        // Every applied delta is published, most of them without removed binding files, so an
        // empty RemovedBindingPaths must purge nothing.
        var act = async () => await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project),
            CancellationToken.None);

        await act.Should().NotThrowAsync();
        await _csharpDiscovery.DidNotReceive().RemoveFilesFromProjectAsync(
            Arg.Any<LspReqnrollProject>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delta_removing_several_binding_files_reparses_each_open_feature_file_once()
    {
        // All removed files are purged in one call, then the project is reconciled once.
        var paths   = new[] { "A.cs", "B.cs", "C.cs" }.Select(f => Path.Combine(_projectFolder, f)).ToArray();
        var openUri = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Open.feature"));
        _bufferService.All.Returns(new[] { new DocumentBuffer(openUri, 1, "Feature: Open\n") });
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(openUri).Returns(new[] { _project });
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { RemovedBindingPaths = paths },
            CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(openUri, CancellationToken.None);

        await _csharpDiscovery.Received(1).RemoveFilesFromProjectAsync(
            _project, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
        await _reparser.Received(1).ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>());
        _rescanDebouncer.Received(1).ScheduleRescan(_project, Arg.Any<Func<CancellationToken, Task>>());
    }

    [Fact]
    public async Task Delta_reconciles_the_open_feature_files_of_a_project_that_consumed_a_removed_binding_file()
    {
        // A test project that consumes a library's bindings holds them in its own registry, so it
        // must reparse after the library's binding file is removed.
        var deletedPath = Path.Combine(_projectFolder, "Steps.cs");
        var consumer    = DiscoveryTestSupport.MakeProject(_ideScope, _externalFolder);
        var consumerUri = DocumentUri.FromFileSystemPath(Path.Combine(_externalFolder, "Consumer.feature"));
        _bufferService.All.Returns(new[] { new DocumentBuffer(consumerUri, 1, "Feature: Consumer\n") });
        _scopeManager.HasBaselineForProject(Arg.Any<LspReqnrollProject>()).Returns(true);
        _scopeManager.GetProjectsForUri(consumerUri).Returns(new[] { consumer });
        _scopeManager.GetIndexedFeatureFiles(Arg.Any<LspReqnrollProject>()).Returns(Array.Empty<string>());
        _csharpDiscovery
            .RemoveFilesFromProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { consumer });

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { RemovedBindingPaths = new[] { deletedPath } },
            CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(consumerUri, CancellationToken.None);

        await _reparser.Received(1).ReparseIfOpenAsync(consumerUri, Arg.Any<CancellationToken>());
        _rescanDebouncer.Received(1).ScheduleRescan(consumer, Arg.Any<Func<CancellationToken, Task>>());
        consumer.Dispose();
    }

    [Fact]
    public async Task Delta_purges_removed_binding_files_before_reparsing_open_feature_files()
    {
        // The purge and the reparse run in one handler, so the reparse always sees the purged
        // registry; nothing depends on the order two separate notifications are handled in.
        var deletedPath = Path.Combine(_projectFolder, "DeletedSteps.cs");
        var openUri     = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Open.feature"));
        _bufferService.All.Returns(new[] { new DocumentBuffer(openUri, 1, "Feature: Open\n") });
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(openUri).Returns(new[] { _project });
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        var purged = false;
        var purgedBeforeReparse = false;
        _csharpDiscovery
            .RemoveFilesFromProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { purged = true; return Task.FromResult<IReadOnlyList<LspReqnrollProject>>([]); });
        _reparser
            .ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>())
            .Returns(_ => { purgedBeforeReparse = purged; return Task.CompletedTask; });

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { RemovedBindingPaths = new[] { deletedPath } },
            CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(openUri, CancellationToken.None);

        await _reparser.Received(1).ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>());
        purgedBeforeReparse.Should().BeTrue();
    }

    [Fact]
    public async Task Delta_without_removed_binding_files_still_reparses_open_feature_files()
    {
        // A delta can re-attribute an already-open buffer (e.g. a Solution Explorer rename), so it
        // reconciles the project's feature files even when it removed no binding file.
        var openUri = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Renamed.feature"));
        _bufferService.All.Returns(new[] { new DocumentBuffer(openUri, 1, "Feature: Renamed\n") });
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(openUri).Returns(new[] { _project });
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project),
            CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(openUri, CancellationToken.None);

        await _reparser.Received(1).ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>());
    }

    // ── Added-binding-file discovery ──────────────────────────────

    [Fact]
    public async Task Delta_adding_binding_files_discovers_them_in_one_call_before_reparsing_once()
    {
        var added   = new[] { "Steps.cs", "Hooks.cs" }.Select(f => Path.Combine(_projectFolder, f)).ToArray();
        var openUri = OpenFeatureFileOwnedBy(_project, Path.Combine(_projectFolder, "Open.feature"));

        var discovered = false;
        var discoveredBeforeReparse = false;
        _csharpDiscovery
            .AddFilesToProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { discovered = true; return Task.FromResult<IReadOnlyList<LspReqnrollProject>>([]); });
        _reparser
            .ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>())
            .Returns(_ => { discoveredBeforeReparse = discovered; return Task.CompletedTask; });

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { AddedBindingPaths = added },
            CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(openUri, CancellationToken.None);

        await _csharpDiscovery.Received(1).AddFilesToProjectAsync(
            _project,
            Arg.Is<IReadOnlyCollection<string>>(paths => paths.SequenceEqual(added)),
            Arg.Is<IReadOnlyCollection<string>>(paths => paths.Count == 0),
            Arg.Any<CancellationToken>());
        await _reparser.Received(1).ReparseIfOpenAsync(openUri, Arg.Any<CancellationToken>());
        discoveredBeforeReparse.Should().BeTrue();
        _rescanDebouncer.Received(1).ScheduleRescan(_project, Arg.Any<Func<CancellationToken, Task>>());
    }

    [Fact]
    public async Task Delta_adding_and_removing_binding_files_discovers_first_and_reconciles_each_consumer_once()
    {
        // A rename: the removed file's bindings still show who consumes the project while the new
        // file is discovered, and a consumer affected by both is reconciled once.
        var added    = new[] { Path.Combine(_projectFolder, "NewSteps.cs") };
        var removed  = new[] { Path.Combine(_projectFolder, "OldSteps.cs") };
        var consumer = DiscoveryTestSupport.MakeProject(_ideScope, _externalFolder);
        var calls    = new List<string>();
        _csharpDiscovery
            .AddFilesToProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { calls.Add("add"); return Task.FromResult<IReadOnlyList<LspReqnrollProject>>([consumer]); });
        _csharpDiscovery
            .RemoveFilesFromProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { calls.Add("remove"); return Task.FromResult<IReadOnlyList<LspReqnrollProject>>([consumer]); });

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project)
            {
                AddedBindingPaths = added,
                RemovedBindingPaths = removed
            },
            CancellationToken.None);

        calls.Should().Equal("add", "remove");
        await _csharpDiscovery.Received(1).AddFilesToProjectAsync(
            _project, Arg.Any<IReadOnlyCollection<string>>(),
            Arg.Is<IReadOnlyCollection<string>>(paths => paths.SequenceEqual(removed)),
            Arg.Any<CancellationToken>());
        _rescanDebouncer.Received(1).ScheduleRescan(_project, Arg.Any<Func<CancellationToken, Task>>());
        _rescanDebouncer.Received(1).ScheduleRescan(consumer, Arg.Any<Func<CancellationToken, Task>>());
        consumer.Dispose();
    }

    [Fact]
    public async Task Delta_adding_an_open_binding_file_publishes_its_diagnostics_after_discovery()
    {
        var addedPath = Path.Combine(_projectFolder, "Steps.cs");
        var addedUri  = DocumentUri.FromFileSystemPath(addedPath);
        var otherUri  = DocumentUri.FromFileSystemPath(Path.Combine(_projectFolder, "Other.cs"));
        _csharpFileTextCache.Update(addedUri, "// open");
        _csharpFileTextCache.Update(otherUri, "// open, not part of the delta");

        await CreateSut().Handle(
            new ProjectMembershipDeltaAppliedNotification(_project) { AddedBindingPaths = new[] { addedPath } },
            CancellationToken.None);

        Received.InOrder(() =>
        {
            _ = _csharpDiscovery.AddFilesToProjectAsync(_project, Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
            _diagnosticsPublisher.Publish(addedUri, null);
        });
        _diagnosticsPublisher.DidNotReceive().Publish(otherUri, Arg.Any<int?>());
    }

    // ── Code-lens refresh signal after full replacement ──────────────────────

    [Fact]
    public async Task FullReplacement_pushes_reqnroll_refreshCodeLens_for_visual_studio()
    {
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        await CreateSut().Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        _languageServer.Received(1).SendNotification(
            "reqnroll/refreshCodeLens",
            Arg.Is<RefreshCodeLensParams>(p => p.ProjectName == _project.ProjectName && p.IsFullReplacement));
    }

    [Fact]
    public async Task Incremental_debounced_action_pushes_refreshCodeLens_with_isFullReplacement_false_for_visual_studio()
    {
        var featureFile = Path.Combine(_projectFolder, "A.feature");
        File.WriteAllText(featureFile, "Feature: A\n");
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(new[] { featureFile });

        Func<CancellationToken, Task>? capturedRescan = null;
        _rescanDebouncer
            .When(d => d.ScheduleRescan(_project, Arg.Any<Func<CancellationToken, Task>>()))
            .Do(ci => capturedRescan = ci.Arg<Func<CancellationToken, Task>>());

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        capturedRescan.Should().NotBeNull();
        await capturedRescan!(CancellationToken.None);

        _languageServer.Received(1).SendNotification(
            "reqnroll/refreshCodeLens",
            Arg.Is<RefreshCodeLensParams>(p => p.ProjectName == _project.ProjectName && !p.IsFullReplacement));
    }

    [Fact]
    public async Task Incremental_change_does_not_push_refreshCodeLens()
    {
        _scopeManager.HasBaselineForProject(_project).Returns(true);

        await CreateSut().Handle(
            new BindingRegistryPatchedNotification(_project),
            CancellationToken.None);

        _languageServer.DidNotReceive().SendNotification(
            "reqnroll/refreshCodeLens", Arg.Any<RefreshCodeLensParams>());
    }

    [Fact]
    public async Task FullReplacement_does_not_push_refreshCodeLens_for_non_visual_studio()
    {
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(Array.Empty<string>());

        // VS Code / Rider use the standard workspace/codeLens/refresh request instead.
        await CreateSut(new ClientIdeContext("vscode")).Handle(
            new BindingRegistryReplacedNotification(_project),
            CancellationToken.None);

        _languageServer.DidNotReceive().SendNotification(
            "reqnroll/refreshCodeLens", Arg.Any<RefreshCodeLensParams>());
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Creates a project whose output assembly exists on disk with the given write time.</summary>
    private LspReqnrollProject MakeProjectWithBuiltAssembly(DateTime assemblyWriteUtc)
    {
        var assemblyPath = Path.Combine(_projectFolder, "bin", "Debug", "App.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
        File.WriteAllText(assemblyPath, "fake-dll");
        File.SetLastWriteTimeUtc(assemblyPath, assemblyWriteUtc);
        return DiscoveryTestSupport.MakeProject(_ideScope, _projectFolder, outputAssemblyPath: assemblyPath);
    }

    /// <summary>Opens a feature buffer that the index attributes to <paramref name="project"/>.</summary>
    private DocumentUri OpenFeatureFileOwnedBy(LspReqnrollProject project, string path)
    {
        var uri = DocumentUri.FromFileSystemPath(path);
        _bufferService.All.Returns(new[] { new DocumentBuffer(uri, 1, "Feature: Open\n") });
        _scopeManager.HasBaselineForProject(project).Returns(true);
        _scopeManager.GetProjectsForUri(uri).Returns(new[] { project });
        _scopeManager.GetIndexedFeatureFiles(project).Returns(Array.Empty<string>());
        return uri;
    }

    /// <summary>Writes a .cs file under the project folder with a controlled last-write time.</summary>
    private string WriteCsFile(string name, string content, DateTime writeUtc)
    {
        var path = Path.Combine(_projectFolder, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, writeUtc);
        return path;
    }

    /// <summary>Marks the project as baselined and attributes the given .cs files to it in the index.</summary>
    private void IndexBindingFiles(LspReqnrollProject project, params string[] bindingFiles)
    {
        _scopeManager.HasBaselineForProject(project).Returns(true);
        _scopeManager.GetBindingFilePathsForProject(project).Returns(bindingFiles);
        // Keep the (separate) feature-file scan a no-op for these tests.
        _scopeManager.GetIndexedFeatureFiles(project).Returns(Array.Empty<string>());
        // ResolveOwners is the authoritative ownership check CollectCsFilesToReconcile uses for
        // open .cs buffers — stub it consistently with an indexed binding file's real ownership.
        foreach (var path in bindingFiles)
        {
            var uri = DocumentUri.FromFileSystemPath(path);
            _scopeManager.ResolveOwners(uri).Returns(new[] { project });
        }
    }

    private static bool PathEq(string actual, string expected)
        => string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);

    private static bool FilePathMatches(DocumentUri uri, string expected)
    {
        var actual = uri.GetFileSystemPath();
        return string.Equals(
            actual  is null ? null : Path.GetFullPath(actual),
            Path.GetFullPath(expected),
            StringComparison.OrdinalIgnoreCase);
    }
}
