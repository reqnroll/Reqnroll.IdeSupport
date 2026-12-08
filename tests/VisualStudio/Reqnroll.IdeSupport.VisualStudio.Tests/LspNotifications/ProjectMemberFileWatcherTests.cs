using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.LspNotifications;

/// <summary>
/// <see cref="ProjectMemberFileWatcher"/> against a fake file system and a hand-driven quiet period.
/// <see cref="ProjectMemberFileWatcherDiskTests"/> runs it against real folders.
/// </summary>
public class ProjectMemberFileWatcherTests : IDisposable
{
    private const int Feature = 0;
    private const int Binding = 1;
    private const string Tfm = ".NETCoreApp,Version=v8.0";

    private const string ProjectFolder = @"C:\repo\Specs";
    private const string ProjectFile = @"C:\repo\Specs\Specs.csproj";
    private const string Steps = @"C:\repo\Specs\StepDefinitions\Steps.cs";
    private const string Hooks = @"C:\repo\Specs\StepDefinitions\Hooks.cs";
    private const string FeatureFile = @"C:\repo\Specs\Features\Cart.feature";
    private const string LinkedSteps = @"C:\repo\Shared\SharedSteps.cs";
    private const string ReqnrollJson = @"C:\repo\Specs\reqnroll.json";

    private readonly FakeFileSystem _disk = new();
    private readonly ManualQuietPeriod _quietPeriod = new();
    private readonly List<ProjectMemberFileChanges> _reported = new();
    private readonly ProjectMemberFileWatcher _sut;

    public ProjectMemberFileWatcherTests()
    {
        _sut = new ProjectMemberFileWatcher(
            _disk,
            elapsed => { _quietPeriod.Elapsed = elapsed; return _quietPeriod; },
            _reported.AddRange,
            NullLogger.Instance);
    }

    public void Dispose() => _sut.Dispose();

    private void Load(string projectFile, params string[] paths)
    {
        foreach (var path in paths)
            _disk.Files.Add(path);
        _sut.SetProjectFiles(projectFile, Tfm, paths.Select(p => new ProjectMemberFile(p, RoleOf(p))));
        _quietPeriod.Elapse();
    }

    private static int RoleOf(string path) => path.EndsWith(".feature") ? Feature : Binding;

    private static MemberFileChange Removed(string path) => new(path, RoleOf(path), MemberFileChangeKind.Removed);

    private static MemberFileChange Restored(string path) => new(path, RoleOf(path), MemberFileChangeKind.Restored);

    [Fact]
    public void A_deleted_member_file_is_reported_with_its_project_and_role()
    {
        Load(ProjectFile, Steps, FeatureFile);

        _disk.Delete(Steps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle();
        _reported[0].ProjectFile.Should().Be(ProjectFile);
        _reported[0].TargetFrameworkMoniker.Should().Be(Tfm);
        _reported[0].Files.Should().Equal(Removed(Steps));
    }

    [Fact]
    public void Nothing_is_reported_until_the_quiet_period_elapses()
    {
        Load(ProjectFile, Steps);

        _disk.Delete(Steps);

        _reported.Should().BeEmpty();
        _quietPeriod.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void A_file_written_again_within_the_quiet_period_is_not_reported()
    {
        Load(ProjectFile, Steps);

        _disk.Delete(Steps);
        _disk.Create(Steps);
        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    [Fact]
    public void Many_deletions_are_reported_in_one_batch_per_project()
    {
        Load(ProjectFile, Steps, Hooks, FeatureFile);

        _disk.Delete(Steps);
        _disk.Delete(Hooks);
        _disk.Delete(FeatureFile);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle();
        _reported[0].Files.Should().BeEquivalentTo(new[] { Removed(Steps), Removed(Hooks), Removed(FeatureFile) });
    }

    [Fact]
    public void A_file_of_two_projects_is_reported_for_both()
    {
        Load(ProjectFile, Steps, LinkedSteps);
        Load(@"C:\repo\Other\Other.csproj", LinkedSteps);

        _disk.Delete(LinkedSteps);
        _quietPeriod.Elapse();

        _reported.Select(p => p.ProjectFile).Should()
            .BeEquivalentTo(ProjectFile, @"C:\repo\Other\Other.csproj");
        _reported.Should().OnlyContain(p => p.Files.Single() == Removed(LinkedSteps));
    }

    [Fact]
    public void A_removed_file_that_comes_back_is_reported_as_restored_once()
    {
        Load(ProjectFile, Steps);
        _disk.Delete(Steps);
        _quietPeriod.Elapse();
        _reported.Clear();

        _disk.Create(Steps);
        _quietPeriod.Elapse();
        _disk.Create(Steps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Restored(Steps));
    }

    [Fact]
    public void An_event_for_a_folder_checks_every_member_file_below_it()
    {
        Load(ProjectFile, Steps, Hooks, FeatureFile);

        // A folder moved away raises one event, for the folder only.
        _disk.Files.Remove(Steps);
        _disk.Files.Remove(Hooks);
        _disk.Raise(@"C:\repo\Specs\StepDefinitions");
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().BeEquivalentTo(new[] { Removed(Steps), Removed(Hooks) });
    }

    [Fact]
    public void A_failed_watch_checks_the_files_below_it_and_is_replaced()
    {
        Load(ProjectFile, Steps, FeatureFile);
        var failed = _disk.Watches.Single();

        _disk.Files.Remove(Steps); // lost event
        failed.Fail(new InternalBufferOverflowException());
        _quietPeriod.Elapse();

        failed.Disposed.Should().BeTrue();
        _disk.ActiveWatches.Should().ContainSingle().Which.Should().NotBeSameAs(failed);
        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(Steps));
    }

    [Fact]
    public void Changes_of_other_files_do_not_postpone_the_check()
    {
        Load(ProjectFile, Steps);

        _disk.Raise(@"C:\repo\Specs\obj\Debug\net8.0\Specs.AssemblyInfo.cs");
        _disk.Raise(@"C:\repo\Specs\bin\Debug\net8.0\Specs.dll");
        _disk.Raise(@"C:\repo\Specs\notes.txt");

        _quietPeriod.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Files_below_the_projects_bin_and_obj_folders_are_ignored()
    {
        var generated = @"C:\repo\Specs\obj\Debug\Cart.feature.cs";
        var output = @"C:\repo\Specs\bin\Debug\Copied.feature";
        var binFolderDeeperDown = @"C:\repo\Specs\Warehouse\Bin\BinSteps.cs";
        Load(ProjectFile, generated, output, binFolderDeeperDown);

        _disk.Delete(generated);
        _disk.Delete(output);
        _disk.Delete(binFolderDeeperDown);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(binFolderDeeperDown));
    }

    [Fact]
    public void The_project_folder_is_watched_with_subfolders_and_an_outside_folder_on_its_own()
    {
        Load(ProjectFile, Steps, LinkedSteps);

        _disk.ActiveWatches.Select(w => (w.Folder, w.IncludeSubfolders)).Should()
            .BeEquivalentTo(new[] { (ProjectFolder, true), (@"C:\repo\Shared", false) });

        _disk.Delete(LinkedSteps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(LinkedSteps));
    }

    [Fact]
    public void A_folder_already_covered_by_another_watch_is_not_watched_again()
    {
        Load(@"C:\repo\Specs\Nested\Nested.csproj", @"C:\repo\Specs\Nested\NestedSteps.cs");
        Load(ProjectFile, Steps);

        _disk.ActiveWatches.Select(w => w.Folder).Should().Equal(ProjectFolder);
    }

    [Fact]
    public void Removing_a_project_releases_the_watches_only_it_needed()
    {
        Load(ProjectFile, Steps, LinkedSteps);
        Load(@"C:\repo\Other\Other.csproj", @"C:\repo\Other\OtherSteps.cs", LinkedSteps);

        _sut.RemoveProject(ProjectFile.ToUpperInvariant());

        _disk.ActiveWatches.Select(w => w.Folder).Should().BeEquivalentTo(@"C:\repo\Other", @"C:\repo\Shared");
        _disk.Delete(Steps);
        _quietPeriod.Elapse();
        _reported.Should().BeEmpty();
    }

    [Fact]
    public void Clearing_releases_every_watch()
    {
        Load(ProjectFile, Steps, LinkedSteps);

        _sut.Clear();

        _disk.ActiveWatches.Should().BeEmpty();
    }

    [Fact]
    public void Disposing_releases_every_watch_and_reports_nothing_afterwards()
    {
        Load(ProjectFile, Steps);
        _disk.Delete(Steps);

        _sut.Dispose();
        _quietPeriod.Elapse();
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Hooks, Binding) });

        _disk.ActiveWatches.Should().BeEmpty();
        _quietPeriod.Disposed.Should().BeTrue();
        _reported.Should().BeEmpty();
    }

    [Fact]
    public void A_baseline_listing_a_missing_file_reports_it()
    {
        _disk.Files.Add(Steps);
        _sut.SetProjectFiles(ProjectFile, Tfm,
            new[] { new ProjectMemberFile(Steps, Binding), new ProjectMemberFile(Hooks, Binding) });

        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(Hooks));
    }

    [Fact]
    public void A_deleted_file_is_still_reported_when_a_baseline_without_it_comes_first()
    {
        Load(ProjectFile, Steps, LinkedSteps);

        _disk.Delete(LinkedSteps);
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(LinkedSteps));
        _disk.ActiveWatches.Select(w => w.Folder).Should().Equal(ProjectFolder);
    }

    [Fact]
    public void A_file_left_out_of_a_baseline_but_still_on_disk_is_forgotten()
    {
        Load(ProjectFile, Steps, Hooks);

        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });
        _quietPeriod.Elapse();
        _disk.Delete(Hooks);
        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    [Fact]
    public void A_removal_Visual_Studio_reported_itself_is_not_reported_again()
    {
        Load(ProjectFile, Steps);

        _disk.Delete(Steps);
        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(Steps, Binding, Added: false) });
        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    [Fact]
    public void A_file_Visual_Studio_reported_as_added_is_watched()
    {
        Load(ProjectFile, Steps);
        _disk.Files.Add(LinkedSteps);

        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(LinkedSteps, Binding, Added: true) });
        _disk.Delete(LinkedSteps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(LinkedSteps));
    }

    [Fact]
    public void A_delta_for_a_project_without_a_baseline_is_ignored()
    {
        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(Steps, Binding, Added: true) });

        _disk.Watches.Should().BeEmpty();
    }

    [Fact]
    public void A_project_removed_while_files_are_looked_up_is_not_reported()
    {
        Load(ProjectFile, Steps);
        _disk.Delete(Steps);
        _disk.OnLookup = () =>
        {
            _disk.OnLookup = null;
            _sut.RemoveProject(ProjectFile);
        };

        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    [Fact]
    public void A_folder_that_cannot_be_watched_does_not_stop_the_others()
    {
        _disk.Unwatchable.Add(@"C:\repo\Shared");
        Load(ProjectFile, Steps, LinkedSteps);

        _disk.Delete(Steps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle().Which.Files.Should().Equal(Removed(Steps));
    }

    private static WatchedFileChange Watched(string path, WatchedFileChangeType type) => new(path, type);

    private void ShouldHaveReportedOnly(params WatchedFileChange[] expected)
    {
        _reported.Should().ContainSingle();
        _reported[0].Files.Should().BeEmpty("a change of content is not a change of membership");
        _reported[0].WatchedFiles.Should().Equal(expected);
    }

    [Fact]
    public void A_changed_configuration_file_is_reported_as_a_watched_file_change()
    {
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps);

        _disk.Modify(ReqnrollJson);
        _quietPeriod.Elapse();
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Changed));
    }

    [Fact]
    public void A_created_configuration_file_is_reported()
    {
        Load(ProjectFile, Steps);

        _disk.Create(ReqnrollJson);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Created));
    }

    [Fact]
    public void A_deleted_configuration_file_is_reported()
    {
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps);

        _disk.Delete(ReqnrollJson);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Deleted));
    }

    [Theory]
    [InlineData("specflow.json")]
    [InlineData("App.config")]
    [InlineData("specsync.json")]
    [InlineData("deveroom.json")]
    public void Every_configuration_file_the_server_reads_is_tracked(string fileName)
    {
        Load(ProjectFile, Steps);

        _disk.Create(Path.Combine(ProjectFolder, fileName));
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(Path.Combine(ProjectFolder, fileName), WatchedFileChangeType.Created));
    }

    [Fact]
    public void A_configuration_file_deleted_and_written_again_within_the_quiet_period_is_reported_as_changed()
    {
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps);

        _disk.Delete(ReqnrollJson);
        _disk.Files.Add(ReqnrollJson);
        _disk.Modify(ReqnrollJson);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Changed));
    }

    [Fact]
    public void A_configuration_change_is_still_reported_when_a_baseline_comes_first()
    {
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps);

        _disk.Modify(ReqnrollJson);
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Changed));
    }

    [Fact]
    public void A_project_without_member_files_has_its_folder_watched_for_configuration_files()
    {
        _sut.SetProjectFiles(ProjectFile, Tfm, Array.Empty<ProjectMemberFile>());
        _quietPeriod.Elapse();

        _disk.ActiveWatches.Select(w => (w.Folder, w.IncludeSubfolders)).Should().Equal((ProjectFolder, false));
        _disk.Create(ReqnrollJson);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(ReqnrollJson, WatchedFileChangeType.Created));
    }

    [Fact]
    public void A_feature_file_changed_on_disk_is_reported_as_changed()
    {
        Load(ProjectFile, Steps, FeatureFile);

        _disk.Modify(FeatureFile);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Watched(FeatureFile, WatchedFileChangeType.Changed));
    }

    [Fact]
    public void Content_changes_of_generated_code_and_folders_do_not_start_a_check()
    {
        var codeBehind = @"C:\repo\Specs\Features\Cart.feature.cs";
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps, FeatureFile, codeBehind);

        _disk.Modify(codeBehind);
        _disk.RaiseContentChanged(@"C:\repo\Specs\StepDefinitions");

        _quietPeriod.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void A_configuration_file_of_a_removed_project_is_not_reported()
    {
        _disk.Files.Add(ReqnrollJson);
        Load(ProjectFile, Steps);

        _sut.RemoveProject(ProjectFile);
        _disk.Modify(ReqnrollJson);
        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    // ── Content of C# files ──────────────────────────────────────────────────

    private static WatchedFileChange Changed(string path) => new(path, WatchedFileChangeType.Changed);

    [Fact]
    public void A_changed_binding_file_is_reported_as_a_watched_file_change()
    {
        Load(ProjectFile, Steps, Hooks);

        _disk.Modify(Steps);
        _quietPeriod.Elapse();
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    [Fact]
    public void Loading_a_project_does_not_report_its_binding_files_as_changed()
    {
        Load(ProjectFile, Steps, Hooks);

        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(Hooks, Binding, Added: true) });
        _quietPeriod.Elapse();

        _reported.Should().BeEmpty();
    }

    [Fact]
    public void A_binding_file_changed_before_its_first_check_is_reported()
    {
        _disk.Files.Add(Steps);
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });

        _disk.Modify(Steps);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    [Fact]
    public void A_binding_file_added_by_Visual_Studio_and_then_changed_is_reported()
    {
        Load(ProjectFile, Steps);
        _disk.Files.Add(Hooks);

        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(Hooks, Binding, Added: true) });
        _disk.Modify(Hooks);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Hooks));
    }

    [Fact]
    public void A_content_change_is_still_reported_when_a_baseline_comes_first()
    {
        Load(ProjectFile, Steps);

        _disk.Modify(Steps);
        _sut.SetProjectFiles(ProjectFile, Tfm, new[] { new ProjectMemberFile(Steps, Binding) });
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    [Fact]
    public void A_content_change_is_still_reported_when_Visual_Studio_adds_the_file_again_first()
    {
        Load(ProjectFile, Steps);

        _disk.Modify(Steps);
        _sut.ApplyDelta(ProjectFile, new[] { new ProjectFileDelta(Steps, Binding, Added: true) });
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    [Fact]
    public void A_binding_file_deleted_and_written_again_within_the_quiet_period_is_reported_as_changed()
    {
        Load(ProjectFile, Steps);

        _disk.Delete(Steps);
        _disk.Files.Add(Steps);
        _disk.Modify(Steps);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    [Fact]
    public void Many_changed_binding_files_are_reported_in_one_batch()
    {
        Load(ProjectFile, Steps, Hooks, LinkedSteps);

        _disk.Modify(Steps);
        _disk.Modify(Hooks);
        _disk.Modify(LinkedSteps);
        _quietPeriod.Elapse();

        _reported.Should().ContainSingle();
        _reported[0].Files.Should().BeEmpty();
        _reported[0].WatchedFiles.Should().BeEquivalentTo(new[] { Changed(Steps), Changed(Hooks), Changed(LinkedSteps) });
    }

    [Fact]
    public void A_removed_binding_file_that_comes_back_changed_is_reported_as_restored_only()
    {
        Load(ProjectFile, Steps);
        _disk.Delete(Steps);
        _quietPeriod.Elapse();
        _reported.Clear();

        _disk.Modify(Steps); // written while it is not there: the new file has another stamp
        _disk.Create(Steps);
        _quietPeriod.Elapse();

        var report = _reported.Should().ContainSingle().Which;
        report.Files.Should().Equal(Restored(Steps));
        report.WatchedFiles.Should().BeEmpty("the server reads a file the delta adds");

        _reported.Clear();
        _disk.Modify(Steps);
        _quietPeriod.Elapse();

        ShouldHaveReportedOnly(Changed(Steps));
    }

    private sealed class ManualQuietPeriod : IQuietPeriodTimer
    {
        public Action Elapsed { get; set; } = () => { };
        public bool IsRunning { get; private set; }
        public bool Disposed { get; private set; }

        public void Restart() => IsRunning = true;

        public void Dispose() => Disposed = true;

        public void Elapse()
        {
            IsRunning = false;
            Elapsed();
        }
    }

    private sealed class FakeFileSystem : IMemberFileSystem
    {
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Unwatchable { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<FakeWatch> Watches { get; } = new();
        public IEnumerable<FakeWatch> ActiveWatches => Watches.Where(w => !w.Disposed);
        public Action? OnLookup { get; set; }

        private readonly Dictionary<string, int> _writes = new(StringComparer.OrdinalIgnoreCase);

        public bool FileExists(string path)
        {
            OnLookup?.Invoke();
            return Files.Contains(path);
        }

        public FileStamp? GetFileStamp(string path)
        {
            OnLookup?.Invoke();
            if (!Files.Contains(path))
                return null;
            _writes.TryGetValue(path, out var writes);
            return new FileStamp(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(writes), 10);
        }

        public IDisposable Watch(string folder, bool includeSubfolders, Action<string> pathChanged,
            Action<string> contentChanged, Action<Exception> failed)
        {
            if (Unwatchable.Contains(folder))
                throw new UnauthorizedAccessException();

            var watch = new FakeWatch(folder, includeSubfolders, pathChanged, contentChanged, failed);
            Watches.Add(watch);
            return watch;
        }

        public void Create(string path)
        {
            Files.Add(path);
            Raise(path);
        }

        public void Delete(string path)
        {
            Files.Remove(path);
            Raise(path);
        }

        /// <summary>Writes a file that is already there.</summary>
        public void Modify(string path)
        {
            _writes.TryGetValue(path, out var writes);
            _writes[path] = writes + 1;
            RaiseContentChanged(path);
        }

        /// <summary>Notifies the watches that cover <paramref name="path"/>.</summary>
        public void Raise(string path)
        {
            foreach (var watch in Covering(path))
                watch.PathChanged(path);
        }

        public void RaiseContentChanged(string path)
        {
            foreach (var watch in Covering(path))
                watch.ContentChanged(path);
        }

        private List<FakeWatch> Covering(string path) => ActiveWatches
            .Where(watch => watch.IncludeSubfolders
                ? PathUtils.IsUnderFolder(path, watch.Folder)
                : string.Equals(Path.GetDirectoryName(path), watch.Folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private sealed class FakeWatch : IDisposable
    {
        public FakeWatch(string folder, bool includeSubfolders, Action<string> pathChanged,
            Action<string> contentChanged, Action<Exception> failed)
        {
            Folder = folder;
            IncludeSubfolders = includeSubfolders;
            PathChanged = pathChanged;
            ContentChanged = contentChanged;
            Fail = failed;
        }

        public string Folder { get; }
        public bool IncludeSubfolders { get; }
        public Action<string> PathChanged { get; }
        public Action<string> ContentChanged { get; }
        public Action<Exception> Fail { get; }
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
