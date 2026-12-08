using System;
using System.IO;
using System.Threading;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>The file-system access <see cref="ProjectMemberFileWatcher"/> needs.</summary>
internal interface IMemberFileSystem
{
    /// <summary>Whether the file is on disk.</summary>
    bool FileExists(string path);

    /// <summary>
    /// Watches a folder for files and folders being created, deleted or renamed.
    /// <paramref name="pathChanged"/> gets each affected path (both names of a rename);
    /// <paramref name="failed"/> is called when events may have been lost. Both can be called on any
    /// thread. Returns <see langword="null"/> when there is no such folder.
    /// </summary>
    IDisposable? Watch(string folder, bool includeSubfolders, Action<string> pathChanged, Action<Exception> failed);
}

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
    public IDisposable? Watch(string folder, bool includeSubfolders, Action<string> pathChanged, Action<Exception> failed)
    {
        if (!Directory.Exists(folder))
            return null;

        var watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = includeSubfolders,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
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
