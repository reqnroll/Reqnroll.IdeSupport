using System.Reflection;
using System.Reflection.PortableExecutable;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Connector;

public sealed class OutProcReqnrollConnectorFactoryTests : IDisposable
{
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly LspIdeScope _ideScope;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    public OutProcReqnrollConnectorFactoryTests()
    {
        _ideScope = new LspIdeScope(_logger);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private OutProcReqnrollConnectorFactory CreateSut() => new(_logger);

    [Fact]
    public void Create_returns_generic_connector_when_no_connector_path_configured()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _folder, connectorPath: null);

        var connector = CreateSut().Create(project);

        connector.Should().BeOfType<GenericOutProcReqnrollConnector>();
    }

    [Fact]
    public void Create_returns_custom_connector_when_connector_path_configured()
    {
        var project = DiscoveryTestSupport.MakeProject(
            _ideScope, _folder, connectorPath: @"custom\my-connector.dll");

        var connector = CreateSut().Create(project);

        connector.Should().BeOfType<CustomOutProcReqnrollConnector>();
    }

    [Fact]
    public void Create_uses_the_target_framework_from_the_scope()
    {
        // A netfx TFM must still produce a usable connector instance (path selection is
        // exercised separately in GenericOutProcReqnrollConnectorTests).
        var project = DiscoveryTestSupport.MakeProject(
            _ideScope, _folder, targetFrameworkMoniker: ".NETFramework,Version=v4.7.2");

        var connector = CreateSut().Create(project);

        connector.Should().BeOfType<GenericOutProcReqnrollConnector>();
    }

    // ── Processor architecture handed to the connector ─────────────────────────

    private ProcessorArchitectureSetting ArchitectureOf(OutProcReqnrollConnector connector)
        => (ProcessorArchitectureSetting) typeof(OutProcReqnrollConnector)
            .GetField("_processorArchitecture", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connector)!;

    [Fact]
    public void Create_gives_the_connector_the_x86_architecture_for_an_x86_net_framework_project()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _folder,
            targetFrameworkMoniker: ".NETFramework,Version=v4.8",
            outputAssemblyPath: DiscoveryTestSupport.WriteManagedAssembly(_folder, Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit));

        ArchitectureOf(CreateSut().Create(project)).Should().Be(ProcessorArchitectureSetting.X86);
    }

    [Fact]
    public void Create_gives_the_connector_the_x86_architecture_for_an_AnyCPU_project_with_an_x86_binding_assembly()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _folder,
            targetFrameworkMoniker: ".NETFramework,Version=v4.8",
            outputAssemblyPath: DiscoveryTestSupport.WriteManagedAssembly(_folder, Machine.I386, CorFlags.ILOnly));
        DiscoveryTestSupport.WriteManagedAssembly(_folder, Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit, "ClassLibrary1.dll");
        File.WriteAllText(Path.Combine(_folder, "reqnroll.json"),
            """{ "bindingAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        ArchitectureOf(CreateSut().Create(project)).Should().Be(ProcessorArchitectureSetting.X86);
    }

    [Fact]
    public void Create_reads_the_config_beside_the_built_assembly_when_the_project_folder_has_none()
    {
        // The project folder (no reqnroll.json) and the output folder are different directories.
        var projectFolder = Path.Combine(_folder, "project");
        var outputFolder = Path.Combine(_folder, "project", "bin", "Debug", "net48");
        Directory.CreateDirectory(projectFolder);
        var project = DiscoveryTestSupport.MakeProject(_ideScope, projectFolder,
            targetFrameworkMoniker: ".NETFramework,Version=v4.8",
            outputAssemblyPath: DiscoveryTestSupport.WriteManagedAssembly(outputFolder, Machine.I386, CorFlags.ILOnly));
        DiscoveryTestSupport.WriteManagedAssembly(outputFolder, Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit, "ClassLibrary1.dll");
        File.WriteAllText(Path.Combine(outputFolder, "reqnroll.json"),
            """{ "bindingAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        ArchitectureOf(CreateSut().Create(project)).Should().Be(ProcessorArchitectureSetting.X86);
    }

    [Fact]
    public void Create_does_not_look_for_a_config_file_when_the_project_has_no_folder()
    {
        // A reqnroll.json in the server's working directory must not be picked up for a project
        // that reports no folder.
        var project = DiscoveryTestSupport.MakeProject(_ideScope, projectFolder: "",
            targetFrameworkMoniker: ".NETFramework,Version=v4.8",
            outputAssemblyPath: DiscoveryTestSupport.WriteManagedAssembly(_folder, Machine.I386, CorFlags.ILOnly));

        var create = () => CreateSut().Create(project);

        create.Should().NotThrow();
        ArchitectureOf(create()).Should().Be(ProcessorArchitectureSetting.UseSystem);
    }

    [Fact]
    public void Create_gives_the_connector_the_system_architecture_for_an_AnyCPU_net_framework_project()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _folder,
            targetFrameworkMoniker: ".NETFramework,Version=v4.8",
            outputAssemblyPath: DiscoveryTestSupport.WriteManagedAssembly(_folder, Machine.I386, CorFlags.ILOnly));

        ArchitectureOf(CreateSut().Create(project)).Should().Be(ProcessorArchitectureSetting.UseSystem);
    }
}
