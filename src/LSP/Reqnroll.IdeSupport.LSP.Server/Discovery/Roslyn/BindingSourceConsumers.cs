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
/// </remarks>
internal static class BindingSourceConsumers
{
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
