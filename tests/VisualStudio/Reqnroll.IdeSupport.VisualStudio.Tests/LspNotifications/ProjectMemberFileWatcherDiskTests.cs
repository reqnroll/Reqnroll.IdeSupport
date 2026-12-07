using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.LspNotifications;

/// <summary>
/// <see cref="ProjectMemberFileWatcher"/> with the real <see cref="PhysicalMemberFileSystem"/> and
/// <see cref="QuietPeriodTimer"/> on temporary folders: what a branch switch or <c>git rm</c> does.
/// </summary>
public class ProjectMemberFileWatcherDiskTests : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rnr-watch-" + Guid.NewGuid().ToString("N"));
    private readonly BlockingCollection<ProjectMemberFileChanges> _reports = new();
    private readonly ProjectMemberFileWatcher _sut;
    private readonly string _projectFile;

    public ProjectMemberFileWatcherDiskTests()
    {
        _projectFile = Path.Combine(_root, "Specs", "Specs.csproj");
        _sut = new ProjectMemberFileWatcher(
            new PhysicalMemberFileSystem(),
            elapsed => new QuietPeriodTimer(QuietPeriod, elapsed),
            changes =>
            {
                foreach (var change in changes)
                    _reports.Add(change);
            },
            NullLogger.Instance);
    }

    public void Dispose()
    {
        _sut.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temporary folder.
        }
    }

    private string Write(params string[] segments)
    {
        var path = Path.Combine(_root, Path.Combine(segments));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
        return path;
    }

    private void Load(params string[] paths)
        => _sut.SetProjectFiles(_projectFile, "tfm", paths.Select(p => new ProjectMemberFile(p, 1)));

    /// <summary>Collects reports until <paramref name="count"/> files have been named.</summary>
    private List<MemberFileChange> NextChanges(int count)
    {
        var changes = new List<MemberFileChange>();
        while (changes.Count < count)
        {
            _reports.TryTake(out var report, Timeout).Should().BeTrue("{0} change(s) were expected, got {1}", count, changes.Count);
            changes.AddRange(report!.Files);
        }

        return changes;
    }

    [Fact]
    public void Files_and_folders_deleted_on_disk_are_reported()
    {
        var steps = Write("Specs", "Steps.cs");
        var nested = Write("Specs", "Features", "Cart.cs");
        var kept = Write("Specs", "Kept.cs");
        Load(steps, nested, kept);

        File.Delete(steps);
        Directory.Delete(Path.GetDirectoryName(nested)!, recursive: true);

        NextChanges(2).Should().BeEquivalentTo(new[]
        {
            new MemberFileChange(steps, 1, MemberFileChangeKind.Removed),
            new MemberFileChange(nested, 1, MemberFileChangeKind.Removed),
        });
    }

    [Fact]
    public void A_renamed_folder_reports_its_files_and_renaming_it_back_restores_them()
    {
        var nested = Write("Specs", "Features", "Cart.cs");
        Load(nested);
        var folder = Path.GetDirectoryName(nested)!;

        Directory.Move(folder, folder + "Old");

        NextChanges(1).Single().Kind.Should().Be(MemberFileChangeKind.Removed);

        Directory.Move(folder + "Old", folder);

        NextChanges(1).Single().Kind.Should().Be(MemberFileChangeKind.Restored);
    }

    [Fact]
    public void A_linked_file_is_reported_when_its_whole_folder_outside_the_project_is_deleted()
    {
        var own = Write("Specs", "Steps.cs");
        var linked = Write("Shared", "SharedSteps.cs");
        Load(own, linked);
        var sharedFolder = Path.GetDirectoryName(linked)!;

        Directory.Delete(sharedFolder, recursive: true);

        NextChanges(1).Single().Should().Be(new MemberFileChange(linked, 1, MemberFileChangeKind.Removed));

        // The watch does not keep the folder's name taken.
        Directory.CreateDirectory(sharedFolder);
        File.WriteAllText(linked, "content");
    }

    private WatchedFileChange NextWatchedChange()
    {
        _reports.TryTake(out var report, Timeout).Should().BeTrue("a watched file change was expected");
        report!.Files.Should().BeEmpty();
        return report.WatchedFiles.Should().ContainSingle().Which;
    }

    [Fact]
    public void A_configuration_file_created_edited_and_deleted_on_disk_is_reported()
    {
        var steps = Write("Specs", "Steps.cs");
        Load(steps);
        var config = Path.Combine(_root, "Specs", "reqnroll.json");

        File.WriteAllText(config, "{}");
        NextWatchedChange().Should().Be(new WatchedFileChange(config, WatchedFileChangeType.Created));

        // An in-place edit raises no create, delete or rename event.
        File.WriteAllText(config, "{ \"bindingAssemblies\": [] }");
        NextWatchedChange().Should().Be(new WatchedFileChange(config, WatchedFileChangeType.Changed));

        File.Delete(config);
        NextWatchedChange().Should().Be(new WatchedFileChange(config, WatchedFileChangeType.Deleted));
    }

    // How git replaces a file in a branch switch or a pull: deleted and written anew.
    [Fact]
    public void A_deleted_and_rewritten_file_is_reported_as_changed_not_as_removed()
    {
        var rewritten = Write("Specs", "Rewritten.cs");
        Load(rewritten);

        File.Delete(rewritten);
        File.WriteAllText(rewritten, "new content");

        NextWatchedChange().Should().Be(new WatchedFileChange(rewritten, WatchedFileChangeType.Changed));
    }

    [Fact]
    public void A_binding_file_written_in_place_is_reported_as_changed()
    {
        var steps = Write("Specs", "StepDefinitions", "Steps.cs");
        Load(steps);

        File.WriteAllText(steps, "new content");

        NextWatchedChange().Should().Be(new WatchedFileChange(steps, WatchedFileChangeType.Changed));
    }

    [Theory]
    [InlineData(@"http://localhost/WebSite/reqnroll.json")]
    [InlineData(@"C:\repo\a|b\reqnroll.json")]
    public void A_path_that_is_not_a_file_system_path_has_no_stamp(string path)
        => new PhysicalMemberFileSystem().GetFileStamp(path).Should().BeNull();

    [Fact]
    public void A_large_batch_of_deletions_is_reported_completely()
    {
        var files = Enumerable.Range(0, 1000)
            .Select(i => Write("Specs", "Generated", $"StepDefinitionsWithAFairlyLongName{i}.cs"))
            .ToArray();
        Load(files);

        foreach (var file in files)
            File.Delete(file);

        NextChanges(files.Length).Select(c => c.Path).Should().BeEquivalentTo(files);
    }
}
