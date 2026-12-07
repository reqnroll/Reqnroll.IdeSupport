using System.Diagnostics;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Pipeline;

/// <summary>
/// Branch switch with the solution closed: which closed <c>.cs</c> files the startup reconciliation
/// re-reads after a branch switch, judged against the (older) compiled assembly.
/// </summary>
public class CsFileReconciliationBranchSwitchTests : IDisposable
{
    private readonly ILspWorkspaceScopeManager _scopeManager = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly ICSharpFileTextCache _csharpFileTextCache = new CSharpFileTextCache();
    private readonly IFileSystemForIDE _fileSystem = new FileSystemForIDE();
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly LspIdeScope _ideScope = new(Substitute.For<IIdeSupportLogger>());
    private readonly string _projectFolder = Path.Combine(Path.GetTempPath(), "CFRSBranch_" + Guid.NewGuid().ToString("N"));

    public CsFileReconciliationBranchSwitchTests() => Directory.CreateDirectory(_projectFolder);

    public void Dispose()
    {
        try { if (Directory.Exists(_projectFolder)) Directory.Delete(_projectFolder, recursive: true); }
        catch (Exception ex) { Debug.WriteLine($"CsFileReconciliationBranchSwitchTests: cleanup failed: {ex.Message}"); }
    }

    private CsFileReconciliationSelector CreateSut()
        => new(_scopeManager, _csharpFileTextCache, _fileSystem, _logger);

    private LspReqnrollProject ProjectBuiltAt(DateTime assemblyWriteUtc)
    {
        var assemblyPath = Path.Combine(_projectFolder, "bin", "Debug", "App.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
        File.WriteAllText(assemblyPath, "fake-dll");
        File.SetLastWriteTimeUtc(assemblyPath, assemblyWriteUtc);
        return DiscoveryTestSupport.MakeProject(_ideScope, _projectFolder, outputAssemblyPath: assemblyPath);
    }

    private string WriteCs(string relativePath, string content, DateTime writeUtc)
    {
        var path = Path.Combine(_projectFolder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, writeUtc);
        return path;
    }

    private void Index(LspReqnrollProject project, params string[] bindingFiles)
    {
        _scopeManager.HasBaselineForProject(project).Returns(true);
        _scopeManager.GetBindingFilePathsForProject(project).Returns(bindingFiles);
    }

    private static bool PathEq(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    // ── A5: a hook-only file ──────────────────────────────────────────────────

    [Fact]
    public void A5_closed_hook_only_file_edited_since_the_build_is_selected()
    {
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var hooks = WriteCs("Support/Hooks.cs", "[Binding] class H { [BeforeScenario] void B() {} }", DateTime.UtcNow);
        Index(project, hooks);

        CreateSut().Collect(project).Should().ContainSingle(f => PathEq(f.FilePath, hooks));
        project.Dispose();
    }

    [Fact]
    public void A5_same_hook_only_file_is_selected_without_an_index_baseline()
    {
        // No baseline yet (startup race): the selector falls back to a folder glob, which must
        // also pick up a hook-only file.
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var hooks = WriteCs("Support/Hooks.cs", "[Binding] class H { [BeforeScenario] void B() {} }", DateTime.UtcNow);

        CreateSut().Collect(project).Should().ContainSingle(f => PathEq(f.FilePath, hooks));
        project.Dispose();
    }

    // ── A2: files added by the other branch ───────────────────────────────────

    [Fact]
    public void A2_new_closed_file_with_no_compiled_counterpart_is_selected()
    {
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var unchanged = WriteCs("Steps.cs", "// unchanged", DateTime.UtcNow.AddHours(-3));
        var added = WriteCs("NewSteps.cs", "// added by the other branch", DateTime.UtcNow);
        Index(project, unchanged, added);

        var result = CreateSut().Collect(project);

        result.Should().ContainSingle().Which.FilePath.Should().Match(p => PathEq(p, added));
        project.Dispose();
    }

    // ── A4: a file moved or renamed by the other branch ───────────────────────

    [Fact]
    public void A4_moved_file_is_selected_at_its_new_path_only()
    {
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var oldPath = Path.Combine(_projectFolder, "Steps.cs"); // gone: moved away
        var newPath = WriteCs("StepDefinitions/Steps.cs", "// moved", DateTime.UtcNow);
        Index(project, newPath);

        var result = CreateSut().Collect(project);

        result.Should().ContainSingle(f => PathEq(f.FilePath, newPath));
        result.Should().NotContain(f => PathEq(f.FilePath, oldPath));
        project.Dispose();
    }

    // ── Deleted file: the selector can only hand back files that exist ────────

    [Fact]
    public void Deleted_file_still_listed_in_the_index_does_not_break_selection_of_the_others()
    {
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var deleted = Path.Combine(_projectFolder, "Support", "Deleted.cs"); // never written
        var edited = WriteCs("Steps.cs", "// edited", DateTime.UtcNow);
        Index(project, deleted, edited);

        var act = () => CreateSut().Collect(project);

        act.Should().NotThrow();
        act().Should().ContainSingle(f => PathEq(f.FilePath, edited));
        project.Dispose();
    }

    [Fact]
    public void Deleted_file_is_never_selected_so_reconciliation_alone_cannot_remove_its_bindings()
    {
        // Documents the current limitation: the selector can only hand back files that exist, so a
        // compiled binding whose file was deleted is invisible to the Roslyn reconciliation. Removing
        // it has to happen when the connector's registry is built (see ConnectorDiscoveryStaleBindingTests).
        var project = ProjectBuiltAt(DateTime.UtcNow.AddHours(-2));
        var deleted = Path.Combine(_projectFolder, "Support", "PriceCalculationHooks.cs");
        Index(project, deleted);

        CreateSut().Collect(project).Should().BeEmpty();
        project.Dispose();
    }

    // ── A7: never built ───────────────────────────────────────────────────────

    [Fact]
    public void A7_with_no_assembly_only_open_buffers_are_selected()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _projectFolder);
        var closed = WriteCs("Steps.cs", "// closed", DateTime.UtcNow);
        var open = WriteCs("Open.cs", "// stale disk text", DateTime.UtcNow);
        _csharpFileTextCache.Update(DocumentUri.FromFileSystemPath(open), "// open buffer");
        _scopeManager.ResolveOwners(DocumentUri.FromFileSystemPath(open)).Returns(new[] { project });
        Index(project, closed, open);

        var result = CreateSut().Collect(project);

        result.Should().ContainSingle(f => PathEq(f.FilePath, open) && f.Text == "// open buffer");
        project.Dispose();
    }
}
