using System.Diagnostics;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.Support;

/// <summary>
/// Runs the <em>real</em> ported out-of-process binding discovery against the prebuilt
/// <c>ReqnrollBindingsFixture</c> assembly that is deployed next to the test host, one folder per
/// target framework the fixture is built for.
/// This exercises the genuine connector pipeline end-to-end (connector process →
/// Reqnroll BindingProviderService → DiscoveryResult → BindingImporter → ProjectBindingRegistry).
/// </summary>
public static class FixtureDiscovery
{
    public static string ConnectorsFolder =>
        Path.Combine(AppContext.BaseDirectory, "Connectors");

    /// <summary>The fixture output most specs use: the one the IDE would announce for a net10.0 project.</summary>
    public const string DefaultTargetFramework = "net10.0";

    public static string FixtureFolder => FixtureFolderFor(DefaultTargetFramework);

    public static string FixtureAssemblyPath => FixtureAssemblyPathFor(DefaultTargetFramework);

    /// <summary>The deployed output of the fixture's build for <paramref name="targetFramework"/> (e.g. <c>net481</c>).</summary>
    public static string FixtureFolderFor(string targetFramework) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Bindings", targetFramework);

    public static string FixtureAssemblyPathFor(string targetFramework) =>
        Path.Combine(FixtureFolderFor(targetFramework), "ReqnrollBindingsFixture.dll");

    /// <summary>
    /// The target framework moniker an IDE reports for the fixture's build for
    /// <paramref name="targetFramework"/>; the server picks the connector from it.
    /// </summary>
    public static string TargetFrameworkMonikerFor(string targetFramework) => targetFramework switch
    {
        "net481"  => ".NETFramework,Version=v4.8.1",
        "net8.0"  => ".NETCoreApp,Version=v8.0",
        "net10.0" => ".NETCoreApp,Version=v10.0",
        _ => throw new ArgumentException(
            $"The bindings fixture is not built for '{targetFramework}'.", nameof(targetFramework))
    };

    /// <summary>
    /// The deployed <c>ReqnrollExternalBindingsFixture</c>: a project whose <c>reqnroll.json</c> names
    /// binding assemblies it references as a DLL and as a NuGet package.
    /// </summary>
    public static string ExternalBindingsFixtureFolder =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "ExternalBindings");

    public static string ExternalBindingsFixtureAssemblyPath =>
        Path.Combine(ExternalBindingsFixtureFolder, "ReqnrollExternalBindingsFixture.dll");

    /// <summary>
    /// True when the connector that loads the net10.0 fixtures was deployed. A single net6.0
    /// connector serves every modern .NET target, rolling forward to the fixtures' runtime.
    /// </summary>
    private static bool AreConnectorsAvailable => IsConnectorAvailableFor(DefaultTargetFramework);

    /// <summary>
    /// True when the connector the server picks for <paramref name="targetFramework"/> was deployed:
    /// the single net462 connector for any .NET Framework, or the single net6.0 connector for any modern .NET.
    /// </summary>
    private static bool IsConnectorAvailableFor(string targetFramework) =>
        Directory.Exists(Path.Combine(ConnectorsFolder,
            targetFramework.StartsWith("net4", StringComparison.Ordinal)
                ? "Reqnroll-Generic-net462"
                : "Reqnroll-Generic-net6.0"));

    /// <summary>True when the connector binaries and the external-bindings fixture were both deployed.</summary>
    public static bool IsExternalBindingsFixtureAvailable =>
        AreConnectorsAvailable && File.Exists(ExternalBindingsFixtureAssemblyPath);

    /// <summary>True when the connector binaries and the fixture assembly were both deployed.</summary>
    public static bool IsAvailable => IsAvailableFor(DefaultTargetFramework);

    /// <summary>True when the fixture's build for <paramref name="targetFramework"/> and its connector were both deployed.</summary>
    public static bool IsAvailableFor(string targetFramework) =>
        IsConnectorAvailableFor(targetFramework) && File.Exists(FixtureAssemblyPathFor(targetFramework));

    public static ProjectBindingRegistry Discover(string targetFramework = DefaultTargetFramework)
    {
        var logger = new SilentIdeSupportLogger();
        var scope = BuildScope(logger, targetFramework);
        var factory = new OutProcReqnrollConnectorFactory(logger);
        var service = new ConnectorDiscoveryService(logger, factory, new FileSystemForIDE());

        var (registry, _) = service.RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);
        return registry;
    }

    /// <summary>
    /// Builds the project scope describing the fixture's build for <paramref name="targetFramework"/> via the real
    /// <see cref="LspReqnrollProject"/>, so discovery shares the production configuration
    /// resolution (default configuration → generic connector).
    /// </summary>
    private static IProjectScope BuildScope(IIdeSupportLogger logger, string targetFramework)
    {
        var ideScope = new LspIdeScope(logger);
        var fixtureFolder = FixtureFolderFor(targetFramework);
        var info = new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder        = fixtureFolder,
            ProjectFile            = Path.Combine(fixtureFolder, "ReqnrollBindingsFixture.csproj"),
            ProjectFolder          = fixtureFolder,
            OutputAssemblyPath     = FixtureAssemblyPathFor(targetFramework),
            TargetFrameworkMoniker = TargetFrameworkMonikerFor(targetFramework),
            // The fixture is a Reqnroll project, but only its own assembly is deployed next to
            // the test host -- no Reqnroll.dll in that folder -- so state the package reference
            // explicitly for the Reqnroll-project gate in ConnectorDiscoveryService.
            PackageReferences      =
            [
                new PackageReferenceInfo { PackageId = "Reqnroll", Version = "2.1.0" }
            ]
        };
        return new LspReqnrollProject(info, ideScope);
    }

    private sealed class SilentIdeSupportLogger : IIdeSupportLogger
    {
        public TraceLevel Level => TraceLevel.Off;
        public void Log(LogMessage message) { }
    }
}
