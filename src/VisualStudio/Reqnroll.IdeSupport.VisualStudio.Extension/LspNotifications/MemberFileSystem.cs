using System;
using System.IO;
using System.Security;
using System.Threading;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>The file-system access <see cref="ProjectMemberFileWatcher"/> needs.</summary>
internal interface IMemberFileSystem
{
    /// <summary>Whether the file is on disk.</summary>
    bool FileExists(string path);

    /// <summary>
    /// The stamp of the file's content, or <see langword="null"/> when the file is not on disk or
    /// cannot be looked up. Like <see cref="FileExists"/>, it does not throw for a bad path.
    /// </summary>
    FileStamp? GetFileStamp(string path);

    /// <summary>
    /// Watches a folder for files and folders being created, deleted, renamed or written.
    /// <paramref name="pathChanged"/> gets each path created, deleted or renamed (both names of a
    /// rename); <paramref name="contentChanged"/> gets each path written to, which can also be a
    /// folder whose entries changed; <paramref name="failed"/> is called when events may have been
    /// lost. All can be called on any thread. Returns <see langword="null"/> when there is no such
    /// folder.
    /// </summary>
    IDisposable? Watch(string folder, bool includeSubfolders, Action<string> pathChanged,
        Action<string> contentChanged, Action<Exception> failed);
}

/// <summary>What tells two versions of a file's content apart without reading it.</summary>
internal readonly record struct FileStamp(DateTime LastWriteTimeUtc, long Length);

/// <summary>A timer that fires once, a fixed period after the last <see cref="Restart"/>.</summary>
internal interface IQuietPeriodTimer : IDisposable
{
    /// <summary>Starts the period again.</summary>
    void Restart();
}

/// <summary><see cref="IMemberFileSystem"/> over <see cref="FileSystemWatcher"/>.</summary>
internal sealed class PhysicalMemberFileSystem : IMemberFileSystem
{
    // The largest buffer that also works for network shares; a branch switch raises many events at once.
    private const int BufferSize = 64 * 1024;

    /// <inheritdoc />
    public bool FileExists(string path) => File.Exists(path);

    /// <inheritdoc />
    public FileStamp? GetFileStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException
                                       or UnauthorizedAccessException or SecurityException)
        {
            // A project that is not in a file-system folder (a web site addressed by URL), a path
            // too long for the framework, and the like.
            return null;
        }
    }

    /// <inheritdoc />
    public IDisposable? Watch(string folder, bool includeSubfolders, Action<string> pathChanged,
        Action<string> contentChanged, Action<Exception> failed)
    {
        if (!Directory.Exists(folder))
            return null;

        var watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = includeSubfolders,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                           NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = BufferSize,
        };
        try
        {
            watcher.Created += (_, e) => pathChanged(e.FullPath);
            watcher.Deleted += (_, e) => pathChanged(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                pathChanged(e.OldFullPath);
                pathChanged(e.FullPath);
            };
            watcher.Changed += (_, e) => contentChanged(e.FullPath);
            watcher.Error += (_, e) => failed(e.GetException());
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }
}

/// <summary><see cref="IQuietPeriodTimer"/> over a thread-pool <see cref="Timer"/>.</summary>
internal sealed class QuietPeriodTimer : IQuietPeriodTimer
{
    private readonly Timer _timer;
    private readonly TimeSpan _period;

    /// <summary>Creates a stopped timer that calls <paramref name="elapsed"/> on a thread-pool thread.</summary>
    public QuietPeriodTimer(TimeSpan period, Action elapsed)
    {
        _period = period;
        _timer = new Timer(_ => elapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public void Restart()
    {
        try
        {
            _timer.Change(_period, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // An event arriving while the owner is disposed.
        }
    }

    /// <inheritdoc />
    public void Dispose() => _timer.Dispose();
}
