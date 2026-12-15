using System.Reflection.PortableExecutable;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Connector;

public sealed class TestAssemblyArchitectureTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private string WriteAssembly(Machine machine, CorFlags corFlags, string name = "Tests.dll")
        => DiscoveryTestSupport.WriteManagedAssembly(_folder, machine, corFlags, name);

    // ── RequiresX86Process ────────────────────────────────────────────────────

    [Fact]
    public void An_x86_assembly_requires_an_x86_process()
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeTrue();
    }

    [Fact]
    public void An_AnyCPU_assembly_does_not_require_an_x86_process()
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly);

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeFalse();
    }

    [Fact]
    public void An_AnyCPU_assembly_that_prefers_32_bit_does_not_require_an_x86_process()
    {
        // "Prefer 32-bit" sets both flags; the assembly still loads into a 64-bit process.
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit);

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeFalse();
    }

    [Theory]
    [InlineData(Machine.Amd64)]
    [InlineData(Machine.Arm64)]
    public void A_64_bit_assembly_does_not_require_an_x86_process(Machine machine)
    {
        var path = WriteAssembly(machine, CorFlags.ILOnly);

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeFalse();
    }

    [Fact]
    public void A_missing_assembly_does_not_require_an_x86_process()
    {
        TestAssemblyArchitecture.RequiresX86Process(Path.Combine(_folder, "NotBuiltYet.dll")).Should().BeFalse();
    }

    [Fact]
    public void A_file_that_is_not_an_assembly_does_not_require_an_x86_process()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "Garbage.dll");
        File.WriteAllText(path, "this is not a PE file");

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeFalse();
    }

    [Fact]
    public void An_assembly_locked_by_a_build_is_still_read()
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_assembly_path_does_not_require_an_x86_process(string? path)
    {
        TestAssemblyArchitecture.RequiresX86Process(path).Should().BeFalse();
    }

    // ── Factory: processor architecture resolution ────────────────────────────

    private ProcessorArchitectureSetting Resolve(string assemblyPath, ProcessorArchitectureSetting setting)
    {
        var project = DiscoveryTestSupport.MakeProject(
            new LspIdeScope(Substitute.For<IIdeSupportLogger>()), _folder,
            outputAssemblyPath: assemblyPath, processorArchitecture: setting);
        return OutProcReqnrollConnectorFactory.ResolveProcessorArchitecture(
            project.GetIdeSupportConfiguration(), project.OutputAssemblyPath);
    }

    [Fact]
    public void AutoDetect_selects_x86_for_an_x86_test_assembly()
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);

        Resolve(path, ProcessorArchitectureSetting.AutoDetect).Should().Be(ProcessorArchitectureSetting.X86);
    }

    [Theory]
    [InlineData(Machine.I386, CorFlags.ILOnly)]
    [InlineData(Machine.Amd64, CorFlags.ILOnly)]
    public void AutoDetect_uses_the_system_architecture_for_other_test_assemblies(Machine machine, CorFlags flags)
    {
        var path = WriteAssembly(machine, flags);

        Resolve(path, ProcessorArchitectureSetting.AutoDetect).Should().Be(ProcessorArchitectureSetting.UseSystem);
    }

    [Fact]
    public void AutoDetect_uses_the_system_architecture_when_the_assembly_is_missing()
    {
        Resolve(Path.Combine(_folder, "NotBuiltYet.dll"), ProcessorArchitectureSetting.AutoDetect)
            .Should().Be(ProcessorArchitectureSetting.UseSystem);
    }

    [Theory]
    [InlineData(ProcessorArchitectureSetting.X64)]
    [InlineData(ProcessorArchitectureSetting.UseSystem)]
    public void An_explicit_setting_wins_over_the_detected_architecture(ProcessorArchitectureSetting setting)
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly | CorFlags.Requires32Bit);

        Resolve(path, setting).Should().Be(setting);
    }

    [Fact]
    public void An_explicit_x86_setting_is_kept_for_an_AnyCPU_assembly()
    {
        var path = WriteAssembly(Machine.I386, CorFlags.ILOnly);

        Resolve(path, ProcessorArchitectureSetting.X86).Should().Be(ProcessorArchitectureSetting.X86);
    }
}
