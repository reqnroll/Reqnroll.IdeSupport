using System.Collections.Concurrent;
using System.IO.Abstractions;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Connector;

/// <summary>
/// Which configuration file binding discovery hands to the connector. The connector reads external
/// binding assemblies (<c>stepAssemblies</c>) from it, so a file it is never given silently drops them.
/// </summary>
public class ConnectorDiscoveryConfigFileTests : IDisposable
{
    private const string TargetFramework = ".NETCoreApp,Version=v8.0";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rnr-discovery-cfg-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectFolder;
    private readonly string _outputFolder;
    private readonly string _assemblyPath;

    public ConnectorDiscoveryConfigFileTests()
    {
        // The output folder is deliberately not under the project folder: a project that links a shared
        // configuration file builds into a folder of its own.
        _projectFolder = Path.Combine(_root, "src", "MyApp.Tests");
        _outputFolder = Path.Combine(_root, "artifacts", "bin", "MyApp.Tests");
        Directory.CreateDirectory(_projectFolder);
        Directory.CreateDirectory(_outputFolder);
        _assemblyPath = Path.Combine(_outputFolder, "MyApp.Tests.dll");
        File.WriteAllText(_assemblyPath, "not a real assembly");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class RecordingConnector : OutProcReqnrollConnector
    {
        public List<string> ConfigFilePaths { get; } = new();

        public RecordingConnector()
            : base(
                new IdeSupportConfiguration(),
                Substitute.For<IIdeSupportLogger>(),
                TargetFrameworkMoniker.Create(TargetFramework),
                AppContext.BaseDirectory,
                ProcessorArchitectureSetting.UseSystem,
                DiscoveryTestSupport.MinimalProjectSettings(TargetFrameworkMoniker.Create(TargetFramework)),
                NullLspTelemetryService.Instance)
        {
        }

        public override DiscoveryResult RunDiscovery(string testAssemblyPath, string configFilePath)
        {
            ConfigFilePaths.Add(configFilePath);
            return new DiscoveryResult { StepDefinitions = [], Hooks = [] };
        }

        protected override string GetConnectorPath(List<string> arguments) => "unused";
    }

    private IProjectScope MakeScope()
    {
        var scope = Substitute.For<IProjectScope>();
        scope.OutputAssemblyPath.Returns(_assemblyPath);
        scope.ProjectName.Returns("MyApp.Tests");
        scope.ProjectFolder.Returns(_projectFolder);
        scope.TargetFrameworkMoniker.Returns(TargetFramework);
        scope.Properties.Returns(new ConcurrentDictionary<Type, object>());
        scope.IdeScope.FileSystem.Returns(new FileSystemForIDE());
        scope.PackageReferences.Returns([
            new NuGetPackageReference("Reqnroll.MsTest", new NuGetVersion("2.1.0", "2.1.0"), null)
        ]);
        return scope;
    }

    /// <summary>Runs discovery for the scope and returns the configuration file path the connector was given.</summary>
    private string DiscoverAndGetConfigFilePath()
    {
        var connector = new RecordingConnector();
        var factory = Substitute.For<IOutProcConnectorFactory>();
        factory.Create(Arg.Any<IProjectScope>()).Returns(connector);
        var sut = new ConnectorDiscoveryService(Substitute.For<IIdeSupportLogger>(), factory, new FileSystemForIDE());

        sut.RunDiscovery(MakeScope(), ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        return connector.ConfigFilePaths.Should().ContainSingle("the connector runs exactly once").Subject;
    }

    private string WriteProjectConfig(string fileName = "reqnroll.json")
        => Write(_projectFolder, fileName);

    private string WriteOutputConfig(string fileName = "reqnroll.json")
        => Write(_outputFolder, fileName);

    private static string Write(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        File.WriteAllText(path, "{}");
        return path;
    }

    [Fact]
    public void Uses_the_configuration_file_in_the_project_folder()
    {
        var projectConfig = WriteProjectConfig();

        DiscoverAndGetConfigFilePath().Should().Be(projectConfig);
    }

    [Fact]
    public void Falls_back_to_the_configuration_file_beside_the_built_assembly()
    {
        var outputConfig = WriteOutputConfig();

        DiscoverAndGetConfigFilePath().Should().Be(outputConfig);
    }

    [Fact]
    public void Prefers_the_project_folder_over_the_output_folder()
    {
        var projectConfig = WriteProjectConfig();
        WriteOutputConfig();

        DiscoverAndGetConfigFilePath().Should().Be(projectConfig);
    }

    [Fact]
    public void Passes_an_empty_path_when_neither_folder_has_a_configuration_file()
    {
        DiscoverAndGetConfigFilePath().Should().BeEmpty();
    }

    [Theory]
    [InlineData("specflow.json")]
    [InlineData("App.config")]
    public void Resolves_the_same_files_as_project_settings(string fileName)
    {
        // The resolver is shared with project settings, which also accept these file names.
        var outputConfig = WriteOutputConfig(fileName);

        DiscoverAndGetConfigFilePath().Should().Be(outputConfig);
    }
}
