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

    // ── Binding assemblies named in the configuration file ────────────────────

    private const CorFlags X86Flags = CorFlags.ILOnly | CorFlags.Requires32Bit;

    private string WriteConfig(string json)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "reqnroll.json");
        File.WriteAllText(path, json);
        return path;
    }

    private string AnyCpuTestAssembly() => WriteAssembly(Machine.I386, CorFlags.ILOnly, "Tests.dll");

    [Fact]
    public void An_AnyCPU_test_assembly_with_an_x86_binding_assembly_requires_an_x86_process()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void An_AnyCPU_test_assembly_with_only_AnyCPU_binding_assemblies_does_not_require_an_x86_process()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, CorFlags.ILOnly, "ClassLibrary1.dll");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeFalse();
    }

    [Fact]
    public void Any_one_x86_binding_assembly_among_several_requires_an_x86_process()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, CorFlags.ILOnly, "First.dll");
        WriteAssembly(Machine.I386, X86Flags, "Second.dll");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "First" }, { "assembly": "Second" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void The_SpecFlow_style_stepAssemblies_section_is_read_too()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig("""{ "stepAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void Config_keys_are_case_insensitive_and_comments_and_trailing_commas_are_allowed()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig("""
            {
              // external bindings
              "BindingAssemblies": [ { "Assembly": "ClassLibrary1", }, ],
            }
            """);

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void A_full_assembly_name_is_matched_by_its_simple_name()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig(
            """{ "bindingAssemblies": [ { "assembly": "ClassLibrary1, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void An_x86_binding_executable_is_found_too()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "Bindings.exe");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "Bindings" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
    }

    [Fact]
    public void A_binding_assembly_that_is_not_in_the_test_assembly_folder_is_ignored()
    {
        var test = AnyCpuTestAssembly();
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "NotCopiedToOutput" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeFalse();
    }

    [Fact]
    public void A_binding_assembly_name_with_a_directory_part_is_not_followed()
    {
        var test = DiscoveryTestSupport.WriteManagedAssembly(Path.Combine(_folder, "bin"), Machine.I386, CorFlags.ILOnly);
        // An x86 assembly one level above the test assembly's folder; the name tries to reach it.
        WriteAssembly(Machine.I386, X86Flags, "Outside.dll");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "..\\Outside" }, { "assembly": "../Outside" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{ "bindingAssemblies": "ClassLibrary1" }""")]
    [InlineData("""{ "bindingAssemblies": [ "ClassLibrary1", 5, null, { "assembly": 7 }, { "other": "x" } ] }""")]
    public void An_unreadable_or_unexpected_config_does_not_require_an_x86_process(string json)
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig(json);

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeFalse();
    }

    [Fact]
    public void A_missing_config_file_does_not_require_an_x86_process()
    {
        var test = AnyCpuTestAssembly();
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");

        TestAssemblyArchitecture.RequiresX86Process(test, Path.Combine(_folder, "reqnroll.json")).Should().BeFalse();
        TestAssemblyArchitecture.RequiresX86Process(test, null).Should().BeFalse();
    }

    [Theory]
    [InlineData(Machine.Amd64)]
    [InlineData(Machine.Arm64)]
    public void A_64_bit_test_assembly_never_requires_an_x86_process_whatever_its_binding_assemblies(Machine machine)
    {
        var test = WriteAssembly(machine, CorFlags.ILOnly, "Tests.dll");
        WriteAssembly(Machine.I386, X86Flags, "ClassLibrary1.dll");
        var config = WriteConfig("""{ "bindingAssemblies": [ { "assembly": "ClassLibrary1" } ] }""");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeFalse();
    }

    [Fact]
    public void An_x86_test_assembly_requires_an_x86_process_without_reading_the_config()
    {
        var test = WriteAssembly(Machine.I386, X86Flags, "Tests.dll");
        var config = WriteConfig("{ not json");

        TestAssemblyArchitecture.RequiresX86Process(test, config).Should().BeTrue();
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
