using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;

/// <summary>
/// Finds the projects that consume a <c>.cs</c> binding file without owning it: a Reqnroll test
/// project that references a binding class library (via <c>bindingAssemblies</c> or a project
/// reference) discovers that library's bindings through its own connector run, so its registry
/// holds bindings whose source file belongs to the library project. Live source edits to that
/// file must patch the consuming project's registry too, or its feature files keep matching the
/// stale compiled bindings.
/// </summary>
/// <remarks>
/// A project counts as a consumer only when its current registry has a binding whose
/// <c>SourceLocation.SourceFile</c> is the exact same physical file — the same rule
/// <see cref="Registry.IProjectBindingRegistryLookup.ResolveUsageSearchScope"/> applies — so a
/// project with its own identical-looking copy of the source (e.g. a multi-targeted sibling) is
/// never patched with another project's file.
/// <para>
/// A file that has only just joined a library has no bindings in any registry yet, so
/// <see cref="FindForLibrary"/> recognises the library's consumers by the library's other files
/// instead.
/// </para>
/// </remarks>
internal static class BindingSourceConsumers
{
    /// <summary>
    /// Returns every project that consumes the bindings of <paramref name="library"/>: its current
    /// registry reports a binding declared in a file that only <paramref name="library"/> owns, or
    /// in one of <paramref name="removedFilePaths"/> that no project owns any more. Target-framework
    /// siblings of <paramref name="library"/> are not consumers.
    /// </summary>
    /// <param name="scopeManager">Supplies the live projects and the membership index.</param>
    /// <param name="library">The project whose consumers are wanted.</param>
    /// <param name="removedFilePaths">
    /// Files that have just left <paramref name="library"/>. Their bindings still show who consumed
    /// it, as long as they have not been purged from the registries yet.
    /// </param>
    public static IReadOnlyList<LspReqnrollProject> FindForLibrary(
        ILspWorkspaceScopeManager scopeManager,
        LspReqnrollProject library,
        IReadOnlyCollection<string> removedFilePaths)
    {
        var libraryFiles = scopeManager.GetBindingFilePathsForProject(library).Select(FileKey.FromPath).ToHashSet();
        var removedFiles = removedFilePaths.Select(FileKey.FromPath).ToHashSet();

        bool IsLibraryProject(LspReqnrollProject project)
            => FileKey.FromPath(project.ProjectFullName) == FileKey.FromPath(library.ProjectFullName);

        // A file another project owns too says nothing about which of them a consumer references.
        bool IsFromLibraryOnly(string sourceFile)
        {
            var key = FileKey.FromPath(sourceFile);
            var isCurrent = libraryFiles.Contains(key);
            if (!isCurrent && !removedFiles.Contains(key))
                return false;

            var owners = scopeManager.GetProjectsForUri(DocumentUri.FromFileSystemPath(sourceFile));
            return isCurrent ? owners.All(IsLibraryProject) : owners.Count == 0;
        }

        return scopeManager.GetAllProjects()
            .Where(project => !IsLibraryProject(project) && GetRegistrySourceFiles(project).Any(IsFromLibraryOnly))
            .ToList();
    }

    /// <summary>
    /// Returns every project other than <paramref name="owners"/> whose current registry reports
    /// at least one binding declared in <paramref name="filePath"/>.
    /// </summary>
    public static IReadOnlyList<LspReqnrollProject> Find(
        ILspWorkspaceScopeManager scopeManager,
        string filePath,
        IReadOnlyCollection<LspReqnrollProject> owners)
    {
        List<LspReqnrollProject>? consumers = null;
        foreach (var project in scopeManager.GetAllProjects())
        {
            if (owners.Contains(project))
                continue;
            if (!ReportsBindingsFrom(project, filePath))
                continue;
            (consumers ??= []).Add(project);
        }

        return consumers ?? (IReadOnlyList<LspReqnrollProject>)[];
    }

    /// <summary>
    /// True when <paramref name="project"/>'s current registry has a step definition or hook whose
    /// source file is <paramref name="filePath"/>.
    /// </summary>
    public static bool ReportsBindingsFrom(LspReqnrollProject project, string filePath)
    {
        var registry = GetCurrentRegistry(project);
        return registry is not null && registry.HasAnyBindingFor(filePath);
    }

    /// <summary>
    /// Returns the distinct source files of every binding in <paramref name="project"/>'s current
    /// registry, or an empty set when the project has no registry yet.
    /// </summary>
    public static IReadOnlyCollection<string> GetRegistrySourceFiles(LspReqnrollProject project)
    {
        var registry = GetCurrentRegistry(project);
        if (registry is null)
            return [];

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sd in registry.StepDefinitions)
            AddSourceFile(files, sd.Implementation?.SourceLocation?.SourceFile);
        foreach (var hook in registry.Hooks)
            AddSourceFile(files, hook.Implementation?.SourceLocation?.SourceFile);
        return files;
    }

    private static void AddSourceFile(HashSet<string> files, string? sourceFile)
    {
        if (!string.IsNullOrEmpty(sourceFile))
            files.Add(sourceFile!);
    }

    private static ProjectBindingRegistry? GetCurrentRegistry(LspReqnrollProject project)
    {
        if (!project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
            || obj is not ConnectorBindingRegistryProvider provider)
            return null;

        var registry = provider.Current;
        return ReferenceEquals(registry, ProjectBindingRegistry.Invalid) ? null : registry;
    }
}
