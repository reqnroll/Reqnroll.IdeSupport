using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Workspace;

/// <summary>
/// Covers <see cref="ProjectOwnership"/>: the membership index decides once a baseline has arrived,
/// and the project folder decides before then.
/// </summary>
public class ProjectOwnershipTests : IDisposable
{
    private readonly ILspWorkspaceScopeManager _scopeManager = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly IFileSystemForIDE _fileSystem = new FileSystemForIDE();
    private readonly string _root;
    private readonly string _projectFolder;
    private readonly string _externalFolder;
    private readonly LspReqnrollProject _project;

    public ProjectOwnershipTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ProjectOwnershipTests_" + Guid.NewGuid().ToString("N"));
        _projectFolder = Path.Combine(_root, "proj");
        _externalFolder = Path.Combine(_root, "shared");
        Directory.CreateDirectory(_projectFolder);
        Directory.CreateDirectory(_externalFolder);
        _project = DiscoveryTestSupport.MakeProject(new LspIdeScope(Substitute.For<IIdeSupportLogger>()), _projectFolder);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private static DocumentUri UriOf(string path) => DocumentUri.FromFileSystemPath(path);

    [Fact]
    public void With_a_baseline_a_linked_file_outside_the_folder_is_owned()
    {
        var linked = UriOf(Path.Combine(_externalFolder, "Linked.feature"));
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(linked).Returns([_project]);

        _scopeManager.IsOwnedBy(linked, _project).Should().BeTrue();
    }

    [Fact]
    public void With_a_baseline_a_file_under_the_folder_that_the_index_omits_is_not_owned()
    {
        var excluded = UriOf(Path.Combine(_projectFolder, "Excluded.feature"));
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetProjectsForUri(excluded).Returns([]);

        _scopeManager.IsOwnedBy(excluded, _project).Should().BeFalse();
    }

    [Fact]
    public void Without_a_baseline_ownership_follows_the_project_folder()
    {
        _scopeManager.HasBaselineForProject(_project).Returns(false);

        _scopeManager.IsOwnedBy(UriOf(Path.Combine(_projectFolder, "In.feature")), _project).Should().BeTrue();
        _scopeManager.IsOwnedBy(UriOf(Path.Combine(_externalFolder, "Out.feature")), _project).Should().BeFalse();
    }

    [Fact]
    public void With_a_baseline_the_feature_files_are_the_indexed_ones()
    {
        var indexed = new[] { Path.Combine(_externalFolder, "Linked.feature") };
        File.WriteAllText(Path.Combine(_projectFolder, "OnDisk.feature"), "Feature: x");
        _scopeManager.HasBaselineForProject(_project).Returns(true);
        _scopeManager.GetIndexedFeatureFiles(_project).Returns(indexed);

        _scopeManager.GetFeatureFilePaths(_project, _fileSystem).Should().BeEquivalentTo(indexed);
    }

    [Fact]
    public void Without_a_baseline_the_feature_files_are_those_under_the_project_folder()
    {
        var inside = Path.Combine(_projectFolder, "Sub", "Inside.feature");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        File.WriteAllText(inside, "Feature: x");
        File.WriteAllText(Path.Combine(_projectFolder, "NotAFeature.cs"), "class C {}");
        File.WriteAllText(Path.Combine(_externalFolder, "Outside.feature"), "Feature: y");
        _scopeManager.HasBaselineForProject(_project).Returns(false);

        _scopeManager.GetFeatureFilePaths(_project, _fileSystem).Should().BeEquivalentTo([inside]);
    }

    [Fact]
    public void Without_a_baseline_a_missing_project_folder_has_no_feature_files()
    {
        Directory.Delete(_projectFolder, recursive: true);
        _scopeManager.HasBaselineForProject(_project).Returns(false);

        _scopeManager.GetFeatureFilePaths(_project, _fileSystem).Should().BeEmpty();
    }
}
