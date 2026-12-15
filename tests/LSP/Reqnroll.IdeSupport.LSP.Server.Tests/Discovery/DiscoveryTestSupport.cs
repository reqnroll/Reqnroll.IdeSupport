using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.Common.ProjectSystem.Settings;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;

/// <summary>
/// Shared builders for the connector-discovery unit tests.
/// </summary>
internal static class DiscoveryTestSupport
{
    /// <summary>
    /// Builds a minimal <see cref="ProjectSettings"/> matching what the production factory uses.
    /// </summary>
    public static ProjectSettings MinimalProjectSettings(TargetFrameworkMoniker? tfm)
        => new(
            IdeSupportProjectKind.ReqnrollTestProject,
            tfm!,
            tfm?.Value ?? string.Empty,
            ProjectPlatformTarget.AnyCpu,
            string.Empty,
            string.Empty,
            ReqnrollVersion: null!,
            string.Empty,
            string.Empty,
            ReqnrollProjectTraits.None,
            ProjectProgrammingLanguage.CSharp);

    /// <summary>
    /// Creates a real <see cref="LspReqnrollProject"/> and seeds its property bag with a
    /// configuration provider returning <paramref name="connectorPath"/> so that
    /// <c>GetIdeSupportConfiguration()</c> does not touch the file system.
    /// </summary>
    public static LspReqnrollProject MakeProject(
        IIdeScope ideScope,
        string projectFolder,
        string targetFrameworkMoniker = ".NETCoreApp,Version=v8.0",
        string? outputAssemblyPath = null,
        string? connectorPath = null,
        ProcessorArchitectureSetting processorArchitecture = ProcessorArchitectureSetting.AutoDetect)
    {
        var info = new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder        = projectFolder,
            ProjectFile            = Path.Combine(projectFolder, "MyApp.Tests.csproj"),
            ProjectFolder          = projectFolder,
            OutputAssemblyPath     = outputAssemblyPath
                                     ?? Path.Combine(projectFolder, "bin", "Debug", "MyApp.Tests.dll"),
            TargetFrameworkMoniker = targetFrameworkMoniker
        };

        var project = new LspReqnrollProject(info, ideScope);

        var config = new IdeSupportConfiguration();
        config.BindingDiscovery.ConnectorPath = connectorPath;
        config.ProcessorArchitecture = processorArchitecture;

        var configProvider = Substitute.For<IIdeSupportConfigurationProvider>();
        configProvider.GetConfiguration().Returns(config);

        // Seed the cache slot that GetIdeSupportConfiguration() reads from.
        project.Properties[typeof(IIdeSupportConfigurationProvider)] = configProvider;

        return project;
    }

    /// <summary>
    /// Writes a minimal managed assembly with the given machine type and COR flags, as the compiler
    /// does for each <c>PlatformTarget</c>, and returns its path.
    /// </summary>
    public static string WriteManagedAssembly(string folder, Machine machine, CorFlags corFlags, string fileName = "Tests.dll")
    {
        Directory.CreateDirectory(folder);
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(fileName), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Tests"), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var peBuilder = new ManagedPEBuilder(
            new PEHeaderBuilder(machine, imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder(),
            flags: corFlags);
        var image = new BlobBuilder();
        peBuilder.Serialize(image);

        var path = Path.Combine(folder, fileName);
        using var file = File.Create(path);
        image.WriteContentTo(file);
        return path;
    }

    public static IIdeSupportLogger SilentLogger() => Substitute.For<IIdeSupportLogger>();
}
