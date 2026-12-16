using Reqnroll.IdeSupport.Common.Configuration.Loading;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.Common.ProjectSystem.Settings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;

/// <summary>
/// Default <see cref="IOutProcConnectorFactory"/>.  Builds a generic connector for the
/// project's target framework, or a custom connector when the project's binding-discovery
/// configuration specifies a <see cref="BindingDiscoveryConfiguration.ConnectorPath"/>.
/// </summary>
/// <remarks>
/// The extension folder is resolved from <see cref="AppContext.BaseDirectory"/> so the
/// connector binaries shipped alongside the server process are found automatically.
/// </remarks>
public sealed class OutProcReqnrollConnectorFactory : IOutProcConnectorFactory
{
    private readonly IIdeSupportLogger _logger;

    /// <summary>Initializes a new instance of the <see cref="OutProcReqnrollConnectorFactory"/> class.</summary>
    public OutProcReqnrollConnectorFactory(IIdeSupportLogger logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public OutProcReqnrollConnector Create(IProjectScope scope)
    {
        var configuration   = scope.GetIdeSupportConfiguration();
        var tfm             = TargetFrameworkMoniker.Create(scope.TargetFrameworkMoniker);
        var extensionFolder = AppContext.BaseDirectory;
        var processorArch   = ResolveProcessorArchitecture(configuration, scope.OutputAssemblyPath, FindConfigFile(scope));
        var projectSettings = BuildMinimalProjectSettings(tfm);

        if (processorArch == ProcessorArchitectureSetting.X86 &&
            configuration.ProcessorArchitecture == ProcessorArchitectureSetting.AutoDetect)
            _logger.LogVerbose(
                $"[{scope.ProjectName}] {Path.GetFileName(scope.OutputAssemblyPath)} or one of its binding " +
                "assemblies is built for x86; discovering its bindings with the 32-bit connector.");

        if (configuration.BindingDiscovery.ConnectorPath is not null)
            return new CustomOutProcReqnrollConnector(
                configuration, _logger, tfm, extensionFolder,
                processorArch, projectSettings, NullLspTelemetryService.Instance);

        return new GenericOutProcReqnrollConnector(
            configuration, _logger, tfm, extensionFolder,
            processorArch, projectSettings, NullLspTelemetryService.Instance);
    }

    // The configuration file the connector is given, which names the external binding assemblies it
    // loads: resolved exactly as ConnectorDiscoveryService resolves it.
    private static string? FindConfigFile(IProjectScope scope)
        => ConfigurationFiles.FindPrimaryConfigFile(
            scope.IdeScope.FileSystem, scope.ProjectFolder, scope.OutputAssemblyPath);

    // An explicit setting always wins. Otherwise an x86 test assembly, or an external binding assembly
    // named in the configuration file, can only be loaded by a 32-bit connector process, so it selects
    // X86; everything else uses the system default.
    internal static ProcessorArchitectureSetting ResolveProcessorArchitecture(
        IdeSupportConfiguration configuration, string? testAssemblyPath, string? configFilePath = null)
    {
        if (configuration.ProcessorArchitecture != ProcessorArchitectureSetting.AutoDetect)
            return configuration.ProcessorArchitecture;

        return TestAssemblyArchitecture.RequiresX86Process(testAssemblyPath, configFilePath)
            ? ProcessorArchitectureSetting.X86
            : ProcessorArchitectureSetting.UseSystem;
    }

    /// <summary>
    /// Builds a minimal <see cref="ProjectSettings"/> record with only the fields that the
    /// generic connector uses.  Richer project analysis (Reqnroll version, platform target, etc.)
    /// is a prerequisite improvement tracked as a cleanup item.
    /// </summary>
    private static ProjectSettings BuildMinimalProjectSettings(TargetFrameworkMoniker? tfm)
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
}
