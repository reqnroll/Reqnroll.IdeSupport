using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common.Configuration.EditorConfig;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Features.TextSync;

public class WatchedFilesHandlerTests : IDisposable
{
    private readonly ILspWorkspaceScopeManager      _scopeManager           = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly IMediator                      _mediator               = Substitute.For<IMediator>();
    private readonly IIdeSupportLogger                _logger                 = Substitute.For<IIdeSupportLogger>();
    private readonly IEditorConfigOptionsProvider   _editorConfigProvider   = Substitute.For<IEditorConfigOptionsProvider>();
    private readonly ICSharpBindingDiscoveryService _csharpDiscoveryService = Substitute.For<ICSharpBindingDiscoveryService>();
    private readonly DocumentBufferService          _buffers                = new();
    private readonly IBindingMatchService           _matchService           = Substitute.For<IBindingMatchService>();
    private readonly IDocumentGenerations           _generations            = new DocumentGenerations();
    private readonly IFeatureDocumentReparser       _reparser               = Substitute.For<IFeatureDocumentReparser>();
    private readonly ParseCoordinator               _parseCoordinator;
    private readonly LspIdeScope _ideScope;
    private readonly string _projectFolder;

    public WatchedFilesHandlerTests()
    {
        _ideScope = new LspIdeScope(_logger);
        _parseCoordinator = new ParseCoordinator(_logger);
        _projectFolder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_projectFolder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_projectFolder))
            Directory.Delete(_projectFolder, recursive: true);
    }

    private WatchedFilesHandler CreateSut()
        => new(_scopeManager, _mediator, _logger, _editorConfigProvider, _csharpDiscoveryService,
            _buffers, _matchService, _generations, _reparser, _parseCoordinator);

    private LspReqnrollProject MakeProject()
    {
        var info = new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder        = _projectFolder,
            ProjectFile            = Path.Combine(_projectFolder, "MyApp.Tests.csproj"),
            ProjectFolder          = _projectFolder,
            OutputAssemblyPath     = Path.Combine(_projectFolder, "bin", "Debug", "net8.0", "MyApp.Tests.dll"),
            TargetFrameworkMoniker = ".NETCoreApp,Version=v8.0"
        };
        return new LspReqnrollProject(info, _ideScope);
    }

    private LspProjectScope MakeScope(LspReqnrollProject project)
    {
        var scope = new LspProjectScope(_projectFolder, _ideScope);
        scope.AddOrUpdateProject(new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder        = _projectFolder,
            ProjectFile            = project.ProjectFullName,
            ProjectFolder          = project.ProjectFolder,
            OutputAssemblyPath     = project.OutputAssemblyPath,
            TargetFrameworkMoniker = ".NETCoreApp,Version=v8.0"
        });
        return scope;
    }

    private static DidChangeWatchedFilesParams MakeParams(string filePath, FileChangeType changeType)
    {
        var uri = DocumentUri.FromFileSystemPath(filePath);
        return new DidChangeWatchedFilesParams
        {
            Changes = new Container<FileEvent>(new FileEvent { Uri = uri, Type = changeType })
        };
    }

    // ── No matching project ───────────────────────────────────────────────────

    [Fact]
    public async Task Handle_skips_and_does_not_publish_when_no_project_matches_config_change()
    {
        _scopeManager.GetProjectForUri(Arg.Any<DocumentUri>()).Returns((LspReqnrollProject?)null);

        var sut = CreateSut();
        var configPath = Path.Combine(_projectFolder, "reqnroll.json");
        var result = await sut.Handle(MakeParams(configPath, FileChangeType.Changed), CancellationToken.None);

        result.Should().Be(Unit.Value);
        await _mediator.DidNotReceiveWithAnyArgs()
            .Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());
    }

    // ── Config change with matching project ───────────────────────────────────

    [Fact]
    public async Task Handle_publishes_config_changed_notification_when_the_saved_config_changes_the_configuration()
    {
        var project = MakeProject();
        _scopeManager.GetProjectForUri(Arg.Any<DocumentUri>()).Returns(project);
        _ = project.GetIdeSupportConfigurationProvider();
        var configPath = Path.Combine(_projectFolder, "reqnroll.json");
        File.WriteAllText(configPath, "{ \"language\": { \"feature\": \"fr\" } }");

        await CreateSut().Handle(MakeParams(configPath, FileChangeType.Changed), CancellationToken.None);

        await _mediator.Received(1).Publish(
            Arg.Is<ProjectConfigurationChangedNotification>(n => ReferenceEquals(n.Project, project)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_does_not_publish_when_the_saved_config_leaves_the_configuration_unchanged()
    {
        var project = MakeProject();
        _scopeManager.GetProjectForUri(Arg.Any<DocumentUri>()).Returns(project);
        _ = project.GetIdeSupportConfigurationProvider();
        var configPath = Path.Combine(_projectFolder, "reqnroll.json");
        File.WriteAllText(configPath, "{ \"language\": { \"feature\": \"fr\" } }");
        var sut = CreateSut();
        await sut.Handle(MakeParams(configPath, FileChangeType.Created), CancellationToken.None);
        _mediator.ClearReceivedCalls();

        // Same content, newer timestamp: the file looks modified, the configuration is not.
        File.SetLastWriteTimeUtc(configPath, DateTime.UtcNow.AddMinutes(1));
        await sut.Handle(MakeParams(configPath, FileChangeType.Changed), CancellationToken.None);

        await _mediator.DidNotReceiveWithAnyArgs()
            .Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());
    }

    // ── .editorconfig change ──────────────────────────────────────────────────

    [Fact]
    public async Task Handle_invalidates_editorconfig_cache_on_change()
    {
        _scopeManager.GetScopeForUri(Arg.Any<DocumentUri>()).Returns((LspProjectScope?)null);

        var sut = CreateSut();
        var ecPath = Path.Combine(_projectFolder, ".editorconfig");
        await sut.Handle(MakeParams(ecPath, FileChangeType.Changed), CancellationToken.None);

        _editorConfigProvider.Received(1).InvalidateCache(
            Arg.Is<string>(p => p.EndsWith(".editorconfig")));
    }

    [Fact]
    public async Task Handle_does_not_reload_configuration_or_publish_on_editorconfig_change()
    {
        // Nothing parse- or match-related reads .editorconfig, so a change must not start the
        // configuration cascade (reload plus a reparse of every open feature file).
        var project = MakeProject();
        var scope   = MakeScope(project);
        _scopeManager.GetScopeForUri(Arg.Any<DocumentUri>()).Returns(scope);

        var sut = CreateSut();
        var ecPath = Path.Combine(_projectFolder, ".editorconfig");
        await sut.Handle(MakeParams(ecPath, FileChangeType.Changed), CancellationToken.None);

        _editorConfigProvider.Received(1).InvalidateCache(Arg.Any<string>());
        _scopeManager.DidNotReceiveWithAnyArgs().GetScopeForUri(default!);
        await _mediator.DidNotReceiveWithAnyArgs()
            .Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());
    }

    // ── Output assembly change routes via GetProjectByOutputPath ──────────────

    [Fact]
    public async Task Handle_routes_output_assembly_change_via_output_path_lookup()
    {
        var project = MakeProject();
        _scopeManager.GetProjectByOutputPath(Arg.Any<string>()).Returns(project);

        var sut = CreateSut();
        var dllPath = project.OutputAssemblyPath;
        await sut.Handle(MakeParams(dllPath, FileChangeType.Changed), CancellationToken.None);

        // The output-assembly branch must look up by output path, not by URI.
        _scopeManager.Received().GetProjectByOutputPath(
            Arg.Is<string>(p => p.EndsWith("MyApp.Tests.dll")));
        _scopeManager.DidNotReceive().GetProjectForUri(Arg.Any<DocumentUri>());
    }

    [Fact]
    public async Task Handle_returns_Unit_on_empty_changes()
    {
        var sut = CreateSut();
        var request = new DidChangeWatchedFilesParams { Changes = new Container<FileEvent>() };
        var result = await sut.Handle(request, CancellationToken.None);
        result.Should().Be(Unit.Value);
    }

    // ── GetRegistrationOptions ────────────────────────────────────────────────

    [Fact]
    public void GetRegistrationOptions_watches_reqnroll_json()
    {
        var sut = CreateSut();
        var options = sut.GetRegistrationOptions(null!, null!);
        options.Watchers.Should().ContainSingle(w =>
            w.GlobPattern.ToString()!.Contains("reqnroll.json"));
    }

    [Theory]
    [InlineData("specflow.json")]
    [InlineData("App.config")]
    [InlineData("deveroom.json")]
    [InlineData("specsync.json")]
    public void GetRegistrationOptions_watches_every_configuration_file_the_provider_loads(string fileName)
    {
        var options = CreateSut().GetRegistrationOptions(null!, null!);

        options.Watchers.Should().ContainSingle(w => w.GlobPattern.ToString()!.EndsWith("/" + fileName));
    }

    [Fact]
    public async Task Handle_reloads_and_publishes_when_a_deveroom_json_changes_the_configuration()
    {
        var project = MakeProject();
        _scopeManager.GetProjectForUri(Arg.Any<DocumentUri>()).Returns(project);
        _ = project.GetIdeSupportConfigurationProvider();
        var configPath = Path.Combine(_projectFolder, "deveroom.json");
        File.WriteAllText(configPath, "{ \"defaultFeatureLanguage\": \"fr\" }");

        await CreateSut().Handle(MakeParams(configPath, FileChangeType.Changed), CancellationToken.None);

        await _mediator.Received(1).Publish(
            Arg.Is<ProjectConfigurationChangedNotification>(n => ReferenceEquals(n.Project, project)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void GetRegistrationOptions_watches_editorconfig()
    {
        var sut = CreateSut();
        var options = sut.GetRegistrationOptions(null!, null!);
        options.Watchers.Should().Contain(w =>
            w.GlobPattern.ToString()!.Contains(".editorconfig"));
    }

    [Fact]
    public void GetRegistrationOptions_watches_build_output_assemblies()
    {
        var sut = CreateSut();
        var options = sut.GetRegistrationOptions(null!, null!);
        options.Watchers.Should().Contain(w =>
            w.GlobPattern.ToString()!.Contains("bin") &&
            w.GlobPattern.ToString()!.Contains(".dll"));
    }

    // ── C# source deletion ────────────────────────────────────────────────────

    [Fact]
    public async Task Handle_calls_RemoveFileAsync_when_cs_source_is_deleted()
    {
        var csPath = Path.Combine(_projectFolder, "Steps.cs");
        var sut = CreateSut();
        await sut.Handle(MakeParams(csPath, FileChangeType.Deleted), CancellationToken.None);

        await _csharpDiscoveryService.Received(1)
            .RemoveFileAsync(
                Arg.Is<DocumentUri>(u => u.GetFileSystemPath()!.EndsWith("Steps.cs")),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ignores_cs_source_create_and_change_events()
    {
        var csPath = Path.Combine(_projectFolder, "Steps.cs");
        var sut = CreateSut();

        await sut.Handle(MakeParams(csPath, FileChangeType.Created), CancellationToken.None);
        await sut.Handle(MakeParams(csPath, FileChangeType.Changed), CancellationToken.None);

        await _csharpDiscoveryService.DidNotReceiveWithAnyArgs()
            .RemoveFileAsync(Arg.Any<DocumentUri>(), Arg.Any<CancellationToken>());
    }

    // ── Feature file deletion / re-creation ───────────────────────────────────

    [Theory]
    [InlineData(FileChangeType.Deleted)]
    [InlineData(FileChangeType.Created)]
    public async Task Handle_drops_a_closed_feature_files_match_sets_and_rescans_it_from_disk(FileChangeType changeType)
    {
        var featurePath = Path.Combine(_projectFolder, "Loyalty.feature");
        var uri = DocumentUri.FromFileSystemPath(featurePath);

        await CreateSut().Handle(MakeParams(featurePath, changeType), CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(uri, CancellationToken.None);

        _matchService.Received(1).InvalidateAllForDocument(uri.ToString());
        _generations.Current(uri.ToString()).Should().Be(1, "a scan that read the old text must be rejected");
        await _reparser.Received(1).RescanClosedDocumentAsync(uri, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(FileChangeType.Deleted)]
    [InlineData(FileChangeType.Created)]
    public async Task Handle_leaves_an_open_feature_file_to_its_editor_buffer(FileChangeType changeType)
    {
        var featurePath = Path.Combine(_projectFolder, "Loyalty.feature");
        var uri = DocumentUri.FromFileSystemPath(featurePath);
        _buffers.Update(uri, 1, "Feature: Loyalty\n");

        await CreateSut().Handle(MakeParams(featurePath, changeType), CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(uri, CancellationToken.None);

        _matchService.DidNotReceiveWithAnyArgs().InvalidateAllForDocument(default!);
        _generations.Current(uri.ToString()).Should().Be(0);
        await _reparser.DidNotReceiveWithAnyArgs().RescanClosedDocumentAsync(default!, default);
    }

    [Fact]
    public async Task Handle_ignores_a_feature_file_content_change()
    {
        var featurePath = Path.Combine(_projectFolder, "Loyalty.feature");

        await CreateSut().Handle(MakeParams(featurePath, FileChangeType.Changed), CancellationToken.None);

        _matchService.DidNotReceiveWithAnyArgs().InvalidateAllForDocument(default!);
    }
}
