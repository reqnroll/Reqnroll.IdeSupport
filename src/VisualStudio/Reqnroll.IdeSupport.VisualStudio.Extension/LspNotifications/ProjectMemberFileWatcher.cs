using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Reqnroll.IdeSupport.Common.Configuration.Loading;
using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>
/// Watches files of the loaded projects on disk, for what Visual Studio does not tell the server.
/// Of the feature and C# member files it reports the ones that disappear (and the reported ones that
/// come back): Visual Studio raises no project-document event for a file deleted outside the IDE (a
/// branch switch, <c>git rm</c>), so the server would keep the file's bindings otherwise. Of the C#
/// member files it also reports the ones whose content changed, and of each project's configuration
/// files (<see cref="ConfigurationFiles.WatchedFileNames"/>) the ones created, changed or deleted:
/// Visual Studio never sends <c>workspace/didChangeWatchedFiles</c> for them.
/// </summary>
/// <remarks>
/// <para>
/// A file-system event only marks a path for a check. After a quiet period without further relevant
/// events, each marked file is looked up on disk and reported when it differs from what the server
/// was last told: every file by its existence, a C# or configuration file also by its
/// <see cref="FileStamp"/>. A file deleted and written again is therefore never reported as removed
/// (a C# file is reported as changed), a branch switch reports one batch, and a lost or failed watch
/// is recovered by checking every file below it. Which files are open is not known here: a save in
/// the editor is reported too, and the server ignores it.
/// </para>
/// <para>
/// A project folder holding member files is watched with its subfolders, any other one on its own,
/// and a member file outside every project folder (linked or shared) has its own folder watched.
/// Member files below a project's <c>bin</c> or <c>obj</c> folder are build output and are not
/// watched. Events for anything that is neither a watched file nor a folder holding one are ignored,
/// and so are writes to files whose content is not tracked (feature files and the generated
/// <c>*.feature.cs</c> files among them), so build output does not postpone the quiet period.
/// </para>
/// <para>Thread-safe. The report callback is called on the quiet-period timer's thread.</para>
/// </remarks>
internal sealed class ProjectMemberFileWatcher : IDisposable
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private const int BindingRole = 1; // ProjectFileRole.Binding

    private readonly IMemberFileSystem _fileSystem;
    private readonly Action<IReadOnlyList<ProjectMemberFileChanges>> _report;
    private readonly ILogger _logger;
    private readonly IQuietPeriodTimer _quietPeriod;

    // _checkGate serialises the checks, so their reports keep their order; _gate guards the state and
    // is never held while files are looked up or a report is made.
    private readonly object _checkGate = new();
    private readonly object _gate = new();

    private readonly Dictionary<string, TrackedProject> _projects = new(PathComparer);
    private readonly Dictionary<WatchTarget, IDisposable> _watches = new();
    private readonly HashSet<string> _pending = new(PathComparer);
    private readonly HashSet<string> _unwatchable = new(PathComparer); // folders already warned about
    private HashSet<string>? _relevantPaths;// watched files and their folders; rebuilt on demand
    private HashSet<string>? _contentPaths;// files whose content is tracked; rebuilt on demand
    private bool _disposed;

    /// <summary>Creates a watcher that tracks nothing yet.</summary>
    /// <param name="fileSystem">Looks files up and watches folders.</param>
    /// <param name="createQuietPeriod">Creates the restartable timer that calls the given action once the events stop.</param>
    /// <param name="report">Receives the changes found, grouped by project.</param>
    /// <param name="logger">Logger.</param>
    public ProjectMemberFileWatcher(
        IMemberFileSystem fileSystem,
        Func<Action, IQuietPeriodTimer> createQuietPeriod,
        Action<IReadOnlyList<ProjectMemberFileChanges>> report,
        ILogger logger)
    {
        _fileSystem = fileSystem;
        _report = report;
        _logger = logger;
        _quietPeriod = createQuietPeriod(CheckPendingFiles);
    }

    /// <summary>
    /// Replaces the member files of a project, as a membership baseline does. Every file is checked
    /// after the quiet period, so one that is already missing from disk is reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file the baseline no longer lists gets one more check: Visual Studio may have dropped it
    /// because it was deleted, and a baseline alone does not make the server drop its bindings.
    /// </para>
    /// <para>
    /// The first baseline of a project takes the content of its C# and configuration files as it is
    /// now, which is how the server reads them when the project is loaded. A later baseline keeps what
    /// is already known about them, so a change not yet reported still is.
    /// </para>
    /// </remarks>
    public void SetProjectFiles(string projectFile, string targetFrameworkMoniker, IEnumerable<ProjectMemberFile> files)
    {
        var configurationFiles = LookUpConfigurationFiles(projectFile);
        var project = new TrackedProject(projectFile, targetFrameworkMoniker);
        foreach (var file in files)
        {
            if (LookUpMemberFile(project.Folder, file.Path, file.Role) is { } member)
                project.Files[member.Key] = member;
        }

        lock (_gate)
        {
            if (_disposed)
                return;

            var projectKey = PathUtils.NormalizeForComparison(projectFile);
            if (_projects.TryGetValue(projectKey, out var previous))
            {
                foreach (var file in previous.Files.Values)
                {
                    if (project.Files.TryGetValue(file.Key, out var listed))
                        listed.KeepKnownContent(file);
                    else if (file.Present)
                        project.Files.Add(file.Key, new TrackedFile(file.Key, file.Path, file.Role, isDropped: true));
                }
            }

            foreach (var file in configurationFiles)
            {
                project.ConfigurationFiles[file.Key] =
                    previous is not null && previous.ConfigurationFiles.TryGetValue(file.Key, out var known)
                        ? known
                        : file;
            }

            _projects[projectKey] = project;
            OnMembershipChanged(project);
        }
    }

    /// <summary>
    /// Applies membership changes Visual Studio reported itself. A removed file is forgotten, whether
    /// or not it is still on disk. Ignored for a project with no baseline yet.
    /// </summary>
    public void ApplyDelta(string projectFile, IEnumerable<ProjectFileDelta> entries)
    {
        var folder = FolderOf(projectFile);
        var changes = entries
            .Select(entry => (Entry: entry, Added: entry.Added ? LookUpMemberFile(folder, entry.Path, entry.Role) : null))
            .ToList();

        lock (_gate)
        {
            if (_disposed || !_projects.TryGetValue(PathUtils.NormalizeForComparison(projectFile), out var project))
                return;

            foreach (var (entry, added) in changes)
            {
                if (!entry.Added)
                {
                    project.Files.Remove(PathUtils.NormalizeForComparison(entry.Path));
                }
                else if (added is not null)
                {
                    if (project.Files.TryGetValue(added.Key, out var known))
                        added.KeepKnownContent(known);
                    project.Files[added.Key] = added;
                }
            }

            OnMembershipChanged(project);
        }
    }

    /// <summary>Forgets a project and releases the watches only it needed.</summary>
    public void RemoveProject(string projectFile)
    {
        lock (_gate)
        {
            if (_disposed || !_projects.Remove(PathUtils.NormalizeForComparison(projectFile)))
                return;

            InvalidatePathSets();
            SyncWatches();
        }
    }

    /// <summary>Forgets every project and releases every watch.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _projects.Clear();
            _pending.Clear();
            InvalidatePathSets();
            SyncWatches();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Clear();
        }

        _quietPeriod.Dispose();
    }

    // The entry for a member file, with its content as it is on disk now; null for a file that is not
    // watched. Called without _gate, because it looks the file up.
    private TrackedFile? LookUpMemberFile(string projectFolder, string path, int role)
    {
        var key = PathUtils.NormalizeForComparison(path);
        if (key.Length == 0 || IsBuildOutput(projectFolder, key))
            return null;

        // Generated feature code-behind holds no bindings.
        return role == BindingRole && !key.EndsWith(".feature.cs", StringComparison.OrdinalIgnoreCase)
            ? TrackedFile.Source(key, path, role, _fileSystem.GetFileStamp(path))
            : new TrackedFile(key, path, role);
    }

    // The project's configuration files as they are on disk now, absent ones included so that
    // creating one is noticed. Called without _gate, because it looks files up.
    private List<TrackedFile> LookUpConfigurationFiles(string projectFile)
    {
        var folder = FolderOf(projectFile);
        if (folder.Length == 0)
            return new List<TrackedFile>();

        return ConfigurationFiles.WatchedFileNames
            .Select(name => Path.Combine(folder, name))
            .Select(path => TrackedFile.Configuration(
                PathUtils.NormalizeForComparison(path), path, _fileSystem.GetFileStamp(path)))
            .ToList();
    }

    private static string FolderOf(string projectFile)
        => Path.GetDirectoryName(PathUtils.NormalizeForComparison(projectFile)) ?? string.Empty;

    private static bool IsBuildOutput(string projectFolder, string path)
        => PathUtils.IsUnderFolder(path, Path.Combine(projectFolder, "bin")) ||
           PathUtils.IsUnderFolder(path, Path.Combine(projectFolder, "obj"));

    // Called under _gate.
    private void OnMembershipChanged(TrackedProject project)
    {
        project.UpdateFolders();
        InvalidatePathSets();
        SyncWatches();

        foreach (var file in project.AllFiles)
            _pending.Add(file.Key);
        _quietPeriod.Restart();
    }

    // Called under _gate.
    private void InvalidatePathSets()
    {
        _relevantPaths = null;
        _contentPaths = null;
    }

    // Called under _gate. Starts the watches the tracked files need and stops the others.
    private void SyncWatches()
    {
        var wanted = WantedWatches();

        foreach (var target in _watches.Keys.Where(t => !wanted.Contains(t)).ToList())
        {
            _watches[target].Dispose();
            _watches.Remove(target);
        }

        foreach (var target in wanted)
        {
            if (_watches.ContainsKey(target))
                continue;

            try
            {
                var watch = _fileSystem.Watch(
                    target.Folder, target.IncludeSubfolders, OnPathEvent, OnContentEvent,
                    ex => OnWatchFailed(target, ex));
                if (watch is not null)
                    _watches.Add(target, watch);
            }
            catch (Exception ex)
            {
                // Retried at every change of membership, so only the first failure is a warning.
                _logger.Log(
                    _unwatchable.Add(target.Folder) ? LogLevel.Warning : LogLevel.Debug, ex,
                    "ProjectMemberFileWatcher: cannot watch {Folder}; files deleted or changed there outside " +
                    "Visual Studio are not noticed until the next build.", target.Folder);
            }
        }
    }

    // Called under _gate.
    private HashSet<WatchTarget> WantedWatches()
    {
        // Shortest first, so a project folder nested in another one is already covered.
        var recursive = new List<string>();
        foreach (var folder in _projects.Values
                     .Where(p => p.HasFilesInFolder)
                     .Select(p => p.Folder)
                     .OrderBy(f => f.Length))
        {
            if (!recursive.Any(root => IsSameOrUnder(folder, root)))
                recursive.Add(folder);
        }

        var wanted = new HashSet<WatchTarget>(recursive.Select(f => new WatchTarget(f, IncludeSubfolders: true)));
        var single = _projects.Values.SelectMany(p => p.OutsideFolders)
            .Concat(_projects.Values.Where(p => p.ConfigurationFiles.Count > 0).Select(p => p.Folder));
        foreach (var folder in single)
        {
            if (!recursive.Any(root => IsSameOrUnder(folder, root)))
                wanted.Add(new WatchTarget(folder, IncludeSubfolders: false));
        }

        return wanted;
    }

    private static bool IsSameOrUnder(string folder, string root)
        => PathComparer.Equals(folder, root) || PathUtils.IsUnderFolder(folder, root);

    private void OnPathEvent(string path)
        => MarkForCheck(path, () => _relevantPaths ??= BuildRelevantPaths());

    // Only a write to a file whose content is tracked counts; a folder reports one whenever anything
    // in it changes.
    private void OnContentEvent(string path)
        => MarkForCheck(path, () => _contentPaths ??= BuildContentPaths());

    // paths is called under _gate.
    private void MarkForCheck(string path, Func<HashSet<string>> paths)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                var key = PathUtils.NormalizeForComparison(path);
                if (!paths().Contains(key))
                    return;

                _pending.Add(key);
                _quietPeriod.Restart();
            }
        }
        catch (Exception ex)
        {
            // Raised on a thread-pool thread: an escaping exception would end the Visual Studio process.
            _logger.LogWarning(ex, "ProjectMemberFileWatcher: could not handle a change of {Path}.", path);
        }
    }

    private void OnWatchFailed(WatchTarget target, Exception error)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || !_watches.TryGetValue(target, out var watch))
                    return;

                // Events may be lost (the buffer overflowed, or the folder was deleted): replace the
                // watch at the next check and look at every file below the folder.
                _logger.LogDebug(error, "ProjectMemberFileWatcher: watch of {Folder} failed.", target.Folder);
                watch.Dispose();
                _watches.Remove(target);
                _pending.Add(target.Folder);
                _quietPeriod.Restart();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ProjectMemberFileWatcher: could not recover the watch of {Folder}.", target.Folder);
        }
    }

    // Called under _gate.
    private HashSet<string> BuildRelevantPaths()
    {
        var relevant = new HashSet<string>(PathComparer);
        foreach (var key in _projects.Values.SelectMany(p => p.AllFiles).Select(f => f.Key))
        {
            // Stops at the first folder already present: its parents are present too.
            for (var path = key; !string.IsNullOrEmpty(path) && relevant.Add(path); path = Path.GetDirectoryName(path))
            {
            }
        }

        return relevant;
    }

    // Called under _gate.
    private HashSet<string> BuildContentPaths()
        => new(_projects.Values.SelectMany(p => p.AllFiles).Where(f => f.TracksContent).Select(f => f.Key),
            PathComparer);

    // Called under _gate.
    private bool IsPending(string key)
    {
        for (var path = key; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
        {
            if (_pending.Contains(path!))
                return true;
        }

        return false;
    }

    private void CheckPendingFiles()
    {
        try
        {
            lock (_checkGate)
            {
                var changes = FindChanges();
                if (changes.Count > 0)
                    _report(changes);
            }
        }
        catch (Exception ex)
        {
            // Raised on a timer thread: an escaping exception would end the Visual Studio process.
            _logger.LogWarning(ex, "ProjectMemberFileWatcher: checking changed files failed.");
        }
    }

    private IReadOnlyList<ProjectMemberFileChanges> FindChanges()
    {
        List<(TrackedProject Project, TrackedFile File)> candidates;
        lock (_gate)
        {
            if (_disposed || _pending.Count == 0)
                return Array.Empty<ProjectMemberFileChanges>();

            SyncWatches(); // before looking at the files, so nothing happens unseen in between
            candidates = _projects.Values
                .SelectMany(project => project.AllFiles.Select(file => (Project: project, File: file)))
                .Where(c => IsPending(c.File.Key))
                .ToList();
            _pending.Clear();
        }

        var found = candidates
            .Select(c => (c.Project, c.File, Disk: LookUp(c.File)))
            .ToList();

        lock (_gate)
        {
            if (_disposed)
                return Array.Empty<ProjectMemberFileChanges>();

            var changes = new Dictionary<TrackedProject, (List<MemberFileChange> Members, List<WatchedFileChange> Watched)>();
            var forgotten = new HashSet<TrackedProject>();
            foreach (var (project, file, (exists, stamp)) in found)
            {
                // Skips entries replaced or removed while the files were looked up.
                if (!IsStillTracked(project, file))
                    continue;

                if (file.IsDropped)
                {
                    project.Files.Remove(file.Key);
                    forgotten.Add(project);
                }

                var existenceChanged = file.Present != exists;
                var contentChanged = file.TracksContent && file.Present && exists && file.Stamp != stamp;
                file.Present = exists;
                file.Stamp = stamp;
                if (!existenceChanged && !contentChanged)
                    continue;

                if (!changes.TryGetValue(project, out var projectChanges))
                    changes.Add(project, projectChanges = (new List<MemberFileChange>(), new List<WatchedFileChange>()));

                if (file.Role is { } role)
                {
                    // A membership change is only about whether the file is there: new content must
                    // not reach the server as an added file. The server reads a restored file anyway.
                    if (existenceChanged)
                    {
                        projectChanges.Members.Add(new MemberFileChange(
                            file.Path, role, exists ? MemberFileChangeKind.Restored : MemberFileChangeKind.Removed));
                    }
                    else
                    {
                        projectChanges.Watched.Add(new WatchedFileChange(file.Path, WatchedFileChangeType.Changed));
                    }
                }
                else
                {
                    var type = !exists ? WatchedFileChangeType.Deleted
                        : existenceChanged ? WatchedFileChangeType.Created
                        : WatchedFileChangeType.Changed;
                    projectChanges.Watched.Add(new WatchedFileChange(file.Path, type));
                }
            }

            if (forgotten.Count > 0)
            {
                foreach (var project in forgotten)
                    project.UpdateFolders();
                InvalidatePathSets();
                SyncWatches();
            }

            return changes
                .Select(c => new ProjectMemberFileChanges(
                    c.Key.ProjectFile, c.Key.TargetFrameworkMoniker, c.Value.Members, c.Value.Watched))
                .ToList();
        }
    }

    // A file whose content is tracked is looked up once, so its existence and stamp agree.
    private (bool Exists, FileStamp? Stamp) LookUp(TrackedFile file)
    {
        if (!file.TracksContent)
            return (_fileSystem.FileExists(file.Path), null);

        var stamp = _fileSystem.GetFileStamp(file.Path);
        return (stamp is not null, stamp);
    }

    // Called under _gate.
    private bool IsStillTracked(TrackedProject project, TrackedFile file)
        => _projects.TryGetValue(PathUtils.NormalizeForComparison(project.ProjectFile), out var current) &&
           ReferenceEquals(current, project) &&
           (file.Role is null ? project.ConfigurationFiles : project.Files).TryGetValue(file.Key, out var currentFile) &&
           ReferenceEquals(currentFile, file);

    private sealed class TrackedProject
    {
        public TrackedProject(string projectFile, string targetFrameworkMoniker)
        {
            ProjectFile = projectFile;
            TargetFrameworkMoniker = targetFrameworkMoniker;
            Folder = FolderOf(projectFile);
        }

        public string ProjectFile { get; }
        public string TargetFrameworkMoniker { get; }
        public string Folder { get; }
        public Dictionary<string, TrackedFile> Files { get; } = new(PathComparer);

        /// <summary>Not members of the project, so never part of a membership delta.</summary>
        public Dictionary<string, TrackedFile> ConfigurationFiles { get; } = new(PathComparer);

        public IEnumerable<TrackedFile> AllFiles => Files.Values.Concat(ConfigurationFiles.Values);
        public bool HasFilesInFolder { get; private set; }
        public IReadOnlyCollection<string> OutsideFolders { get; private set; } = Array.Empty<string>();

        public void UpdateFolders()
        {
            HasFilesInFolder = Files.Keys.Any(key => PathUtils.IsUnderFolder(key, Folder));
            OutsideFolders = Files.Keys
                .Where(key => !PathUtils.IsUnderFolder(key, Folder))
                .Select(Path.GetDirectoryName)
                .Where(folder => !string.IsNullOrEmpty(folder))
                .Select(folder => folder!)
                .Distinct(PathComparer)
                .ToList();
        }
    }

    private sealed class TrackedFile
    {
        public TrackedFile(string key, string path, int? role, bool isDropped = false)
        {
            Key = key;
            Path = path;
            Role = role;
            IsDropped = isDropped;
        }

        /// <summary>A configuration file as found on disk; <paramref name="stamp"/> is null when it is not there.</summary>
        public static TrackedFile Configuration(string key, string path, FileStamp? stamp)
            => new(key, path, role: null) { TracksContent = true, Present = stamp is not null, Stamp = stamp };

        /// <summary>
        /// A member file whose content is tracked. The server counts it as there even when
        /// <paramref name="stamp"/> is null, so that a missing file is reported.
        /// </summary>
        public static TrackedFile Source(string key, string path, int role, FileStamp? stamp)
            => new(key, path, role) { TracksContent = true, Stamp = stamp };

        /// <summary>
        /// Takes over what the server was last told about the content from the entry this one replaces,
        /// so a change not yet reported still is. An entry of a file reported as removed knows nothing.
        /// </summary>
        public void KeepKnownContent(TrackedFile known)
        {
            if (TracksContent && known.TracksContent && known.Present)
                Stamp = known.Stamp;
        }

        public string Key { get; }
        public string Path { get; }

        /// <summary>The wire value of a member file's role; null for a configuration file.</summary>
        public int? Role { get; }

        /// <summary>True for a member the latest baseline left out, which is forgotten after one check.</summary>
        public bool IsDropped { get; }

        /// <summary>Whether a write to the file is to be noticed, not only whether the file is there.</summary>
        public bool TracksContent { get; private set; }

        /// <summary>Whether the server was last told that the file is there.</summary>
        public bool Present { get; set; } = true;

        /// <summary>The content the server was last told about, for a file whose content is tracked.</summary>
        public FileStamp? Stamp { get; set; }
    }

    private readonly record struct WatchTarget(string Folder, bool IncludeSubfolders)
    {
        public bool Equals(WatchTarget other)
            => IncludeSubfolders == other.IncludeSubfolders && PathComparer.Equals(Folder, other.Folder);

        public override int GetHashCode()
            => PathComparer.GetHashCode(Folder) ^ IncludeSubfolders.GetHashCode();
    }
}

/// <summary>What happened to a member file on disk.</summary>
internal enum MemberFileChangeKind
{
    /// <summary>The file is gone.</summary>
    Removed,

    /// <summary>A file reported as removed is there again.</summary>
    Restored,
}

/// <summary>One member file found changed on disk; <paramref name="Role"/> is the wire value of the file's membership role.</summary>
internal readonly record struct MemberFileChange(string Path, int Role, MemberFileChangeKind Kind);

/// <summary>
/// What was found changed on disk for one project: the member files that disappeared or came back
/// (<paramref name="Files"/>, a membership change) and the files to report through
/// <c>workspace/didChangeWatchedFiles</c> (<paramref name="WatchedFiles"/>).
/// </summary>
internal sealed record ProjectMemberFileChanges(
    string ProjectFile, string TargetFrameworkMoniker, IReadOnlyList<MemberFileChange> Files,
    IReadOnlyList<WatchedFileChange> WatchedFiles);
