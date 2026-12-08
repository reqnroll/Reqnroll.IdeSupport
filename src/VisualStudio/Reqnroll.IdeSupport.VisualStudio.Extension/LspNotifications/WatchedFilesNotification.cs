using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>What happened to a file, with the values of the LSP <c>FileChangeType</c>.</summary>
internal enum WatchedFileChangeType
{
    /// <summary>The file appeared.</summary>
    Created = 1,

    /// <summary>The content of the file changed.</summary>
    Changed = 2,

    /// <summary>The file is gone.</summary>
    Deleted = 3,
}

/// <summary>One file to report to the server as changed on disk.</summary>
internal readonly record struct WatchedFileChange(string Path, WatchedFileChangeType Type);

/// <summary>
/// The <c>workspace/didChangeWatchedFiles</c> notification the extension sends itself, because
/// Visual Studio does not act on the server's file-watcher registration.
/// </summary>
internal static class WatchedFilesNotification
{
    /// <summary>Serializes the notification's params. Pure, so it can run on any thread.</summary>
    public static string SerializeParams(IEnumerable<WatchedFileChange> changes)
        => JsonConvert.SerializeObject(
            new
            {
                changes = changes.Select(c => new { uri = new Uri(c.Path).AbsoluteUri, type = (int)c.Type }),
            },
            Formatting.None);
}
