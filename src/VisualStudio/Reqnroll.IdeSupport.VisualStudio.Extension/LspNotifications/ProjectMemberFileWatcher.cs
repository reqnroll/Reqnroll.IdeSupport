using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>
/// Watches the feature and C# files of the loaded projects on disk, and reports the ones that
/// disappear (and the reported ones that come back). Visual Studio raises no project-document event
/// for a file deleted outside the IDE (a branch switch, <c>git rm</c>), so the server would keep the
/// file's bindings otherwise.
/// </summary>
/// <remarks>
/// <para>
/// A file-system event only marks a path for a check. After a quiet period without further relevant
/// events, each marked member file is looked up on disk and reported when its existence differs from
/// what the server was last told. A delete-and-rewrite therefore reports nothing, a branch switch
/// reports one batch, and a lost or failed watch is recovered by checking every file below it.
/// </para>
/// <para>
/// Each project folder is watched with its subfolders; a member file outside every project folder
/// (linked or shared) has its own folder watched. Files below a project's <c>bin</c> or <c>obj</c>
/// folder are build output and are not watched. Events for anything that is neither a member file nor
/// a folder holding one are ignored, so build output does not postpone the quiet period.
/// </para>
/// <para>Thread-safe. The report callback is called on the quiet-period timer's thread.</para>
/// </remarks>
internal sealed class ProjectMemberFileWatcher : IDisposable
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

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
    private HashSet<string>? _relevantPaths;// member files and their folders; rebuilt on demand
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
    /// A file the baseline no longer lists gets one more check: Visual Studio may have dropped it
    /// because it was deleted, and a baseline alone does not make the server drop its bindings.
    /// </remarks>
    public void SetProjectFiles(string projectFile, string targetFrameworkMoniker, IEnumerable<ProjectMemberFile> files)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            var project = new TrackedProject(projectFile, targetFrameworkMoniker);
            foreach (var file in files)
                Track(project, file.Path, file.Role);

            var projectKey = PathUtils.NormalizeForComparison(projectFile);
            if (_projects.TryGetValue(projectKey, out var previous))
            {
                foreach (var file in previous.Files.Values.Where(f => f.Present && !project.Files.ContainsKey(f.Key)))
                    project.Files.Add(file.Key, new TrackedFile(file.Key, file.Path, file.Role, isMember: false));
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
        lock (_gate)
        {
            if (_disposed || !_projects.TryGetValue(PathUtils.NormalizeForComparison(projectFile), out var project))
                return;

            foreach (var entry in entries)
            {
                if (entry.Added)
                    Track(project, entry.Path, entry.Role);
                else
                    project.Files.Remove(PathUtils.NormalizeForComparison(entry.Path));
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

            _relevantPaths = null;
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
            _relevantPaths = null;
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

    private static void Track(TrackedProject project, string path, int role)
    {
        var key = PathUtils.NormalizeForComparison(path);
        if (key.Length == 0 || IsBuildOutput(project, key))
            return;

        project.Files[key] = new TrackedFile(key, path, role, isMember: true);
    }

    private static bool IsBuildOutput(TrackedProject project, string path)
        => PathUtils.IsUnderFolder(path, Path.Combine(project.Folder, "bin")) ||
           PathUtils.IsUnderFolder(path, Path.Combine(project.Folder, "obj"));

    // Called under _gate.
    private void OnMembershipChanged(TrackedProject project)
    {
        project.UpdateFolders();
        _relevantPaths = null;
        SyncWatches();

        foreach (var key in project.Files.Keys)
            _pending.Add(key);
        _quietPeriod.Restart();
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
                    target.Folder, target.IncludeSubfolders, OnPathEvent, ex => OnWatchFailed(target, ex));
                if (watch is not null)
                    _watches.Add(target, watch);
            }
            catch (Exception ex)
            {
                // Retried at every change of membership, so only the first failure is a warning.
                _logger.Log(
                    _unwatchable.Add(target.Folder) ? LogLevel.Warning : LogLevel.Debug, ex,
                    "ProjectMemberFileWatcher: cannot watch {Folder}; files deleted there outside Visual Studio " +
                    "are not noticed until the next build.", target.Folder);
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
        foreach (var folder in _projects.Values.SelectMany(p => p.OutsideFolders))
        {
            if (!recursive.Any(root => IsSameOrUnder(folder, root)))
                wanted.Add(new WatchTarget(folder, IncludeSubfolders: false));
        }

        return wanted;
    }

    private static bool IsSameOrUnder(string folder, string root)
        => PathComparer.Equals(folder, root) || PathUtils.IsUnderFolder(folder, root);

    private void OnPathEvent(string path)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                var key = PathUtils.NormalizeForComparison(path);
                _relevantPaths ??= BuildRelevantPaths();
                if (!_relevantPaths.Contains(key))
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
        foreach (var key in _projects.Values.SelectMany(p => p.Files.Keys))
        {
            // Stops at the first folder already present: its parents are present too.
            for (var path = key; !string.IsNullOrEmpty(path) && relevant.Add(path); path = Path.GetDirectoryName(path))
            {
            }
        }

        return relevant;
    }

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
                .SelectMany(project => project.Files.Values.Select(file => (Project: project, File: file)))
                .Where(c => IsPending(c.File.Key))
                .ToList();
            _pending.Clear();
        }

        var found = candidates
            .Select(c => (c.Project, c.File, Exists: _fileSystem.FileExists(c.File.Path)))
            .ToList();

        lock (_gate)
        {
            if (_disposed)
                return Array.Empty<ProjectMemberFileChanges>();

            var changes = new Dictionary<TrackedProject, List<MemberFileChange>>();
            var forgotten = new HashSet<TrackedProject>();
            foreach (var (project, file, exists) in found)
            {
                // Skips entries replaced or removed while the files were looked up.
                if (!IsStillTracked(project, file))
                    continue;

                if (!file.IsMember)
                {
                    project.Files.Remove(file.Key);
                    forgotten.Add(project);
                }

                if (file.Present == exists)
                    continue;

                file.Present = exists;
                if (!changes.TryGetValue(project, out var projectChanges))
                    changes.Add(project, projectChanges = new List<MemberFileChange>());
                projectChanges.Add(new MemberFileChange(
                    file.Path, file.Role, exists ? MemberFileChangeKind.Restored : MemberFileChangeKind.Removed));
            }

            if (forgotten.Count > 0)
            {
                foreach (var project in forgotten)
                    project.UpdateFolders();
                _relevantPaths = null;
                SyncWatches();
            }

            return changes
                .Select(c => new ProjectMemberFileChanges(c.Key.ProjectFile, c.Key.TargetFrameworkMoniker, c.Value))
                .ToList();
        }
    }

    // Called under _gate.
    private bool IsStillTracked(TrackedProject project, TrackedFile file)
        => _projects.TryGetValue(PathUtils.NormalizeForComparison(project.ProjectFile), out var current) &&
           ReferenceEquals(current, project) &&
           project.Files.TryGetValue(file.Key, out var currentFile) &&
           ReferenceEquals(currentFile, file);

    private sealed class TrackedProject
    {
        public TrackedProject(string projectFile, string targetFrameworkMoniker)
        {
            ProjectFile = projectFile;
            TargetFrameworkMoniker = targetFrameworkMoniker;
            Folder = Path.GetDirectoryName(PathUtils.NormalizeForComparison(projectFile)) ?? string.Empty;
        }

        public string ProjectFile { get; }
        public string TargetFrameworkMoniker { get; }
        public string Folder { get; }
        public Dictionary<string, TrackedFile> Files { get; } = new(PathComparer);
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
        public TrackedFile(string key, string path, int role, bool isMember)
        {
            Key = key;
            Path = path;
            Role = role;
            IsMember = isMember;
        }

        public string Key { get; }
        public string Path { get; }
        public int Role { get; }

        /// <summary>False for a file the latest baseline left out, which is forgotten after one check.</summary>
        public bool IsMember { get; }

        /// <summary>Whether the server was last told that the file is there.</summary>
        public bool Present { get; set; } = true;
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

/// <summary>The member files of one project found changed on disk.</summary>
internal sealed record ProjectMemberFileChanges(
    string ProjectFile, string TargetFrameworkMoniker, IReadOnlyList<MemberFileChange> Files);
