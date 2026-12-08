using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Pipeline;

/// <summary>
/// A feature file that leaves a project's membership loses that project's match set when the
/// project's feature files are reconciled. The membership is applied through the real scope manager,
/// so both ways a client reports it (a delta and a new baseline) are exercised as they are wired.
/// </summary>
public sealed class DepartedFeatureFileTests : IDisposable
{
    private const string Tfm = ".NETCoreApp,Version=v8.0";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "rnr-departed-" + Guid.NewGuid().ToString("N"));

    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly IDocumentGenerations _generations = new DocumentGenerations();
    private readonly DocumentBufferService _buffers = new();
    private readonly IFeatureDocumentReparser _reparser = Substitute.For<IFeatureDocumentReparser>();
    private readonly ParseCoordinator _parseCoordinator;
    private readonly BindingMatchService _matchService;
    private readonly LspWorkspaceScopeManager _scopeManager;
    private readonly ProjectFeatureFileReconciler _sut;

    private readonly string _projectFile;
    private readonly string _otherProjectFile;
    private readonly string _feature;
    private readonly DocumentUri _featureUri;

    public DepartedFeatureFileTests()
    {
        Directory.CreateDirectory(_root);
        _projectFile = Path.Combine(_root, "A", "A.csproj");
        _otherProjectFile = Path.Combine(_root, "B", "B.csproj");
        _feature = Path.Combine(_root, "A", "Loyalty.feature");
        _featureUri = DocumentUri.FromFileSystemPath(_feature);

        _parseCoordinator = new ParseCoordinator(_logger);
        _matchService = new BindingMatchService(_generations, _logger);
        _scopeManager = new LspWorkspaceScopeManager(
            new LspIdeScope(_logger), _logger, Substitute.For<MediatR.IMediator>());
        _sut = new ProjectFeatureFileReconciler(
            _buffers, Substitute.For<IGherkinDocumentTaggerService>(), _scopeManager,
            Substitute.For<ILanguageServerFacade>(), new ClientIdeContext("visualstudio"), _reparser,
            Substitute.For<IFeatureRescanDebouncer>(), _parseCoordinator, _logger, new FileSystemForIDE(),
            _generations, _matchService);
    }

    public void Dispose()
    {
        _scopeManager.Dispose();
        _matchService.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private async Task<LspReqnrollProject> LoadProjectAsync(string projectFile)
    {
        var folder = Path.GetDirectoryName(projectFile)!;
        Directory.CreateDirectory(folder);
        await _scopeManager.HandleProjectLoadedAsync(
            new ReqnrollProjectLoadedParams
            {
                WorkspaceFolder = _root,
                ProjectFile = projectFile,
                ProjectFolder = folder,
                OutputAssemblyPath = Path.Combine(folder, "bin", "A.dll"),
                TargetFrameworkMoniker = Tfm
            },
            CancellationToken.None);
        return _scopeManager.GetAllProjects().Single(p => p.ProjectFullName == projectFile);
    }

    private Task AnnounceBaselineAsync(string projectFile, params string[] featureFiles)
        => SendProjectFilesAsync(projectFile, ProjectFilesKind.Baseline, added: true, featureFiles);

    private Task RemoveByDeltaAsync(string projectFile, params string[] featureFiles)
        => SendProjectFilesAsync(projectFile, ProjectFilesKind.Delta, added: false, featureFiles);

    private Task SendProjectFilesAsync(string projectFile, ProjectFilesKind kind, bool added, string[] featureFiles)
        => _scopeManager.HandleProjectFilesAsync(
            new ReqnrollProjectFilesParams
            {
                ProjectFile = projectFile,
                TargetFrameworkMoniker = Tfm,
                Kind = kind,
                Files = featureFiles
                    .Select(path => new ProjectFileEntry { Path = path, Role = ProjectFileRole.Feature, Added = added })
                    .ToArray()
            },
            CancellationToken.None);

    private MatchSetKey StoreMatchSet(string projectFile)
    {
        var matchSet = new FeatureBindingMatchSet(
            _featureUri.ToString(), new ProjectOwner(projectFile, Tfm), documentVersion: null,
            registryVersion: 0, Array.Empty<StepBindingMatch>());
        _matchService.Store(matchSet).Should().Be(StoreOutcome.Accepted);
        return matchSet.Key;
    }

    private bool IsCached(MatchSetKey key) => _matchService.TryGet(key, out _);

    [Fact]
    public async Task A_delta_that_removes_a_feature_file_drops_its_match_set()
    {
        var project = await LoadProjectAsync(_projectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        var key = StoreMatchSet(_projectFile);

        await RemoveByDeltaAsync(_projectFile, _feature);
        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_baseline_without_the_feature_file_drops_its_match_set()
    {
        var project = await LoadProjectAsync(_projectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        var key = StoreMatchSet(_projectFile);

        await AnnounceBaselineAsync(_projectFile);
        await _sut.ReconcileFullyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeFalse();
    }

    [Fact]
    public async Task A_feature_file_that_stays_in_the_project_keeps_its_match_set()
    {
        var project = await LoadProjectAsync(_projectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        var key = StoreMatchSet(_projectFile);

        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);
        await _sut.ReconcileFullyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeTrue();
    }

    [Fact]
    public async Task A_linked_feature_file_removed_from_one_project_keeps_the_other_projects_match_set()
    {
        var project = await LoadProjectAsync(_projectFile);
        await LoadProjectAsync(_otherProjectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        await AnnounceBaselineAsync(_otherProjectFile, _feature);
        var key = StoreMatchSet(_projectFile);
        var otherKey = StoreMatchSet(_otherProjectFile);

        await RemoveByDeltaAsync(_projectFile, _feature);
        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeFalse();
        IsCached(otherKey).Should().BeTrue();
    }

    [Fact]
    public async Task A_removal_reconciled_after_the_file_was_added_back_keeps_the_match_set()
    {
        // Deltas are handled in the background, so the handling of a removal can run after a later
        // delta has already added the file again. What the index says now decides.
        var project = await LoadProjectAsync(_projectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        var key = StoreMatchSet(_projectFile);

        await RemoveByDeltaAsync(_projectFile, _feature);
        await SendProjectFilesAsync(_projectFile, ProjectFilesKind.Delta, added: true, [_feature]);
        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeTrue();
    }

    [Fact]
    public async Task Before_a_baseline_nothing_is_dropped()
    {
        var project = await LoadProjectAsync(_projectFile);
        var key = StoreMatchSet(_projectFile);

        await _sut.ReconcileFullyAsync(project, CancellationToken.None);

        IsCached(key).Should().BeTrue();
    }

    [Fact]
    public async Task An_open_feature_file_that_left_its_only_project_loses_its_match_set_and_is_not_reparsed()
    {
        // The editor still owns the buffer until it sends didClose, but no project counts the file,
        // so reparsing it would only cache it again without an owner.
        var project = await LoadProjectAsync(_projectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        _buffers.Update(_featureUri, 1, "Feature: F\n");
        var key = StoreMatchSet(_projectFile);

        await RemoveByDeltaAsync(_projectFile, _feature);
        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(_featureUri, CancellationToken.None);

        IsCached(key).Should().BeFalse();
        _buffers.TryGet(_featureUri, out _).Should().BeTrue();
        await _reparser.DidNotReceiveWithAnyArgs().ReparseIfOpenAsync(default!, default);
    }

    [Fact]
    public async Task An_open_linked_feature_file_that_left_one_project_is_reparsed_for_the_remaining_one()
    {
        var project = await LoadProjectAsync(_projectFile);
        await LoadProjectAsync(_otherProjectFile);
        await AnnounceBaselineAsync(_projectFile, _feature);
        await AnnounceBaselineAsync(_otherProjectFile, _feature);
        _buffers.Update(_featureUri, 1, "Feature: F\n");
        var key = StoreMatchSet(_projectFile);

        await RemoveByDeltaAsync(_projectFile, _feature);
        await _sut.ReconcileIncrementallyAsync(project, CancellationToken.None);
        await _parseCoordinator.WaitForReadyAsync(_featureUri, CancellationToken.None);

        IsCached(key).Should().BeFalse();
        await _reparser.Received(1).ReparseIfOpenAsync(
            Arg.Is<DocumentUri>(u => FileKey.FromUri(u.ToString()).Equals(FileKey.FromPath(_feature))),
            Arg.Any<CancellationToken>());
    }
}
