using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json;
using Reqnroll.IdeSupport.VisualStudio;
using Reqnroll.IdeSupport.VisualStudio.ProjectSystem;
using Reqnroll.IdeSupport.VisualStudio.Utilities;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

/// <summary>
/// Builds the JSON <c>params</c> payloads for <c>reqnroll/projectLoaded</c> and
/// <c>reqnroll/projectFiles</c> from a DTE <see cref="Project"/>.
/// </summary>
/// <remarks>
/// Extracted from <see cref="VsProjectEventMonitor"/> so the same payload-construction logic is
/// reusable by <see cref="LspProjectPreloadPusher"/>, which pushes the initial project state to
/// the server's <c>ProjectPreloadListener</c> side channel before the real LSP connection exists
/// (see docs/architecture/client-visualstudio.md, eager start and preload). Must be
/// called on the UI thread — all members read DTE/COM state.
/// </remarks>
internal static class VsProjectPayloadBuilder
{
    /// <summary>
    /// Builds the <c>reqnroll/projectLoaded</c> params JSON for a project (paths, TFM, default
    /// namespace, NuGet package references). Reads DTE on the UI thread (switching to it if needed); the NuGet brokered-service query is awaited
    /// rather than blocked on.
    /// </summary>
    /// <returns>
    /// The JSON payload, plus whether NuGet's package references were actually available. When <see langword="false"/>, the payload still carries an empty
    /// <c>packageReferences</c> array (NuGet reported <c>ProjectNotReady</c> or did not answer in time
    /// -- not a real absence of references) -- callers that care about correctness (e.g. <see cref="VsProjectEventMonitor"/>)
    /// should re-send once NuGet's restore actually finishes rather than treating this baseline as final.
    /// </returns>
    public static async Task<ProjectLoadedPayload> BuildProjectLoadedParamsJsonAsync(
        Project project,
        string workspaceFolder,
        IServiceProvider serviceProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        var projectFile   = project.FullName;
        var projectFolder = Path.GetDirectoryName(projectFile) ?? string.Empty;

        var outputAssemblyPath = VsUtils.GetOutputAssemblyPath(project) ?? string.Empty;
        var tfm = VsUtils.GetTargetFrameworkMoniker(project) ?? string.Empty;
        var defaultNamespace = VsUtils.GetDefaultNamespace(project);
        var projectName = project.Name;

        var (packageRefs, packageReferencesReady) =
            await GetPackageReferencesAsync(projectFile, projectName, serviceProvider, logger, cancellationToken);

        var json = SerializeProjectLoadedParams(
            workspaceFolder, projectFile, projectFolder, outputAssemblyPath, tfm, defaultNamespace, packageRefs);
        return new ProjectLoadedPayload(json, packageReferencesReady);
    }

    /// <summary>
    /// Serializes the <c>reqnroll/projectLoaded</c> params from values already read from DTE.
    /// </summary>
    /// <remarks>
    /// <c>defaultNamespace</c> is left out of the JSON when it is <see langword="null"/>, empty or
    /// whitespace, so the server falls back to the project name instead of receiving an unusable
    /// namespace. Pure (no DTE access), so it can run on any thread.
    /// </remarks>
    internal static string SerializeProjectLoadedParams(
        string workspaceFolder,
        string projectFile,
        string projectFolder,
        string outputAssemblyPath,
        string targetFrameworkMoniker,
        string? defaultNamespace,
        object[] packageReferences)
    {
        var paramsObj = new Dictionary<string, object>
        {
            ["workspaceFolder"]        = workspaceFolder,
            ["projectFile"]            = projectFile,
            ["projectFolder"]          = projectFolder,
            ["outputAssemblyPath"]     = outputAssemblyPath,
            ["targetFrameworkMoniker"] = targetFrameworkMoniker,
        };
        if (!string.IsNullOrWhiteSpace(defaultNamespace))
            paramsObj["defaultNamespace"] = defaultNamespace!.Trim();
        paramsObj["packageReferences"] = packageReferences;

        return JsonConvert.SerializeObject(paramsObj, Formatting.None);
    }

    /// <summary>Builds the <c>reqnroll/projectFiles</c> baseline params JSON, listing every feature/binding file in the project. Must run on the UI thread.</summary>
    public static string BuildProjectFilesParamsJson(Project project, ILogger logger)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return SerializeProjectFilesBaseline(ReadProjectFiles(project, logger));
    }

    /// <summary>Reads the project's identity and its feature/binding files. Must run on the UI thread.</summary>
    public static ProjectFilesSnapshot ReadProjectFiles(Project project, ILogger logger)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var tfm = VsUtils.GetTargetFrameworkMoniker(project) ?? string.Empty;
        return new ProjectFilesSnapshot(project.FullName, tfm, ReadMemberFiles(project, logger));
    }

    /// <summary>Serializes the <c>reqnroll/projectFiles</c> params of a baseline. Pure, so it can run on any thread.</summary>
    internal static string SerializeProjectFilesBaseline(ProjectFilesSnapshot snapshot)
        => SerializeProjectFilesParams(
            snapshot.ProjectFile,
            snapshot.TargetFrameworkMoniker,
            kind: 0, // ProjectFilesKind.Baseline = 0
            snapshot.Files.Select(f => new ProjectFileDelta(f.Path, f.Role, Added: true)));

    /// <summary>Serializes the <c>reqnroll/projectFiles</c> params of a delta. Pure, so it can run on any thread.</summary>
    internal static string SerializeProjectFilesDelta(
        string projectFile, string targetFrameworkMoniker, IEnumerable<ProjectFileDelta> entries)
        => SerializeProjectFilesParams(projectFile, targetFrameworkMoniker, kind: 1, entries); // ProjectFilesKind.Delta = 1

    private static string SerializeProjectFilesParams(
        string projectFile, string targetFrameworkMoniker, int kind, IEnumerable<ProjectFileDelta> entries)
    {
        var paramsObj = new
        {
            projectFile,
            targetFrameworkMoniker,
            kind,
            files = entries.Select(e => new { path = e.Path, role = e.Role, added = e.Added }).ToArray(),
        };

        return JsonConvert.SerializeObject(paramsObj, Formatting.None);
    }

    private static IReadOnlyList<ProjectMemberFile> ReadMemberFiles(Project project, ILogger logger)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var entries = new List<ProjectMemberFile>();
            // DTE can surface the same file on more than one path (e.g. a generated .feature.cs is
            // nested under its .feature via DependentUpon, causing the feature node to be walked
            // twice). Deduplicate by full path so the server receives each file once.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in VsUtils.GetPhysicalFileProjectItems(project))
            {
                var path = VsUtils.GetFilePath(item);
                if (path is null)
                    continue;

                int role;
                var ext = Path.GetExtension(path);
                if (ext.Equals(".feature", StringComparison.OrdinalIgnoreCase))
                    role = 0;   // ProjectFileRole.Feature = 0
                else if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    role = 1;   // ProjectFileRole.Binding = 1
                else
                    continue;

                if (!seen.Add(path))
                    continue;

                entries.Add(new ProjectMemberFile(path, role));
            }
            return entries;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "VsProjectPayloadBuilder: could not enumerate project items for {ProjectName}",
                project.Name);
            return Array.Empty<ProjectMemberFile>();
        }
    }

    private static async Task<(object[] References, bool Ready)> GetPackageReferencesAsync(
        string projectFullName, string projectName, IServiceProvider serviceProvider, ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var packages = await VsUtils.GetInstalledNuGetPackagesAsync(serviceProvider, projectFullName, cancellationToken);
            var references = packages
                .Select(p => (object)new
                {
                    packageId   = p.Id,
                    version     = p.Version,
                    installPath = p.InstallPath ?? string.Empty
                })
                .ToArray();
            return (references, true);
        }
        catch (NuGetProjectNotReadyException ex) when (ex.TimedOut)
        {
            // A stalled NuGet service is unexpected (unlike ProjectNotReady below), so
            // it is worth a Warning -- but the package list is just as unknown, so it is retried the
            // same way.
            logger.LogWarning(
                "VsProjectPayloadBuilder: {Reason} ({ProjectName}); sending an empty package list for now.",
                ex.Message, projectName);
            return (Array.Empty<object>(), false);
        }
        catch (NuGetProjectNotReadyException)
        {
            // Routine during solution load, not a failure -- logging it as a Warning is what made
            // the output pane auto-activate on ordinary startup.
            logger.LogDebug(
                "VsProjectPayloadBuilder: NuGet reports {ProjectName} is not ready yet (not nominated/restored); " +
                "sending an empty package list for now.",
                projectName);
            return (Array.Empty<object>(), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "VsProjectPayloadBuilder: could not read NuGet packages for {ProjectName}",
                projectName);
            return (Array.Empty<object>(), true);
        }
    }
}

/// <summary>
/// A built <c>reqnroll/projectLoaded</c> payload plus whether its NuGet package references were
/// actually available -- see <see cref="VsProjectPayloadBuilder.BuildProjectLoadedParamsJsonAsync"/>.
/// </summary>
internal readonly record struct ProjectLoadedPayload(string Json, bool PackageReferencesReady);

/// <summary>A feature or binding file of a project; <paramref name="Role"/> is the wire value of its membership role.</summary>
internal readonly record struct ProjectMemberFile(string Path, int Role);

/// <summary>One entry of a <c>reqnroll/projectFiles</c> notification.</summary>
internal readonly record struct ProjectFileDelta(string Path, int Role, bool Added);

/// <summary>A project's identity and member files, as read from DTE.</summary>
internal sealed record ProjectFilesSnapshot(
    string ProjectFile, string TargetFrameworkMoniker, IReadOnlyList<ProjectMemberFile> Files);
