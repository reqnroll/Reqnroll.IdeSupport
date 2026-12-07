using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Workspace;

/// <summary>
/// The one rule for which files belong to a project. Once the project's membership baseline has
/// arrived, the membership index decides; that covers linked files outside the project folder and
/// leaves out files the project excludes. Before then, a file belongs to the project when it is
/// under the project folder.
/// </summary>
/// <remarks>
/// These are extension methods over <see cref="ILspWorkspaceScopeManager"/> rather than interface
/// members, so a substituted scope manager answers them from its stubbed
/// <see cref="ILspWorkspaceScopeManager.HasBaselineForProject"/>,
/// <see cref="ILspWorkspaceScopeManager.GetProjectsForUri"/> and
/// <see cref="ILspWorkspaceScopeManager.GetIndexedFeatureFiles"/> results.
/// </remarks>
public static class ProjectOwnership
{
    /// <summary>Returns whether <paramref name="uri"/> belongs to <paramref name="project"/>.</summary>
    public static bool IsOwnedBy(
        this ILspWorkspaceScopeManager scopeManager,
        DocumentUri uri,
        LspReqnrollProject project)
    {
        if (scopeManager.HasBaselineForProject(project))
            return scopeManager.GetProjectsForUri(uri).Contains(project);

        return PathUtils.IsUnderFolder(uri.GetFileSystemPath(), project.ProjectFolder);
    }

    /// <summary>
    /// Returns whether <paramref name="project"/>'s membership is known and no longer includes
    /// <paramref name="uri"/>, so nothing derived from the document may be kept for that project.
    /// Before a baseline nothing has left, because the membership has not been reported.
    /// </summary>
    public static bool HasLeftProject(
        this ILspWorkspaceScopeManager scopeManager,
        DocumentUri uri,
        LspReqnrollProject project)
        => scopeManager.HasBaselineForProject(project)
           && !scopeManager.GetProjectsForUri(uri).Contains(project);

    /// <summary>
    /// Returns the paths of the feature files that belong to <paramref name="project"/>: the indexed
    /// feature files once a baseline has arrived, otherwise every <c>.feature</c> file under the
    /// project folder (none when the folder does not exist).
    /// </summary>
    public static IReadOnlyCollection<string> GetFeatureFilePaths(
        this ILspWorkspaceScopeManager scopeManager,
        LspReqnrollProject project,
        IFileSystemForIDE fileSystem)
    {
        if (scopeManager.HasBaselineForProject(project))
            return scopeManager.GetIndexedFeatureFiles(project);

        var projectFolder = project.ProjectFolder;
        if (string.IsNullOrEmpty(projectFolder) || !fileSystem.Directory.Exists(projectFolder))
            return [];

        return fileSystem.Directory
            .EnumerateFiles(projectFolder, "*.feature", SearchOption.AllDirectories)
            .ToList();
    }
}
