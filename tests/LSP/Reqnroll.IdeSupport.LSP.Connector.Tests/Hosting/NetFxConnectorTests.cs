using System.Diagnostics;
using System.Reflection;
using System.Text;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using ReqnrollConnector;

namespace Reqnroll.IdeSupport.LSP.Connector.Tests.Hosting;

/// <summary>
/// The .NET Framework connector is built once, for net462, and serves every .NET Framework
/// project. These tests launch the real connector process (as the LSP server does) against the
/// net481 build of <c>ReqnrollBindingsFixture</c>: a project targeting a newer .NET Framework
/// than the connector itself.
/// </summary>
public class NetFxConnectorTests
{
    private const string FixtureTargetFrameworkName = ".NETFramework,Version=v4.8.1";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);

    private static string ConnectorExe =>
        Path.Combine(GetMetadata("ConnectorNetFxOutputFolder"), "reqnroll-ide-connector.exe");
    private static string FixtureAssemblyPath =>
        Path.Combine(GetMetadata("BindingsFixtureNetFxOutputFolder"), "ReqnrollBindingsFixture.dll");

    [WindowsFact]
    public void Connector_discovers_bindings_from_an_assembly_built_for_a_newer_net_framework()
    {
        var output = RunDiscovery();

        var result = ConnectorJsonSerialization.DeserializeObjectWithMarker<DiscoveryResult>(output);
        result.Should().NotBeNull(output);
        result!.IsFailed.Should().BeFalse(result.ErrorMessage);
        result.StepDefinitions.Select(s => s.Method).Should().Contain(m => m.Contains("CalculatorSteps"));
        result.StepDefinitions.Should().Contain(s => s.Regex != null && s.Regex.Contains("a step only the net481 build defines"));
    }

    [WindowsFact]
    public void Test_AppDomain_runs_with_the_test_assembly_target_framework_not_the_connector_one()
    {
        var output = RunDiscovery();

        var line = output.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.Contains(Runner.TestDomainTargetFrameworkLogPrefix));
        line.Should().NotBeNull($"the connector logs '{Runner.TestDomainTargetFrameworkLogPrefix}<name>'. Output:{Environment.NewLine}{output}");
        var reported = line![(line.IndexOf(Runner.TestDomainTargetFrameworkLogPrefix, StringComparison.Ordinal) + Runner.TestDomainTargetFrameworkLogPrefix.Length)..].Trim();

        reported.Should().Be(FixtureTargetFrameworkName, output);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private static string RunDiscovery()
    {
        File.Exists(ConnectorExe).Should().BeTrue($"the connector's net462 build should produce {ConnectorExe}");
        File.Exists(FixtureAssemblyPath).Should().BeTrue($"the fixture's net481 build should produce {FixtureAssemblyPath}");

        var startInfo = new ProcessStartInfo(ConnectorExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("discovery");
        startInfo.ArgumentList.Add(FixtureAssemblyPath);
        startInfo.ArgumentList.Add("");

        var output = new StringBuilder();
        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(ProcessTimeout))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"The connector did not exit within {ProcessTimeout}. Output:{Environment.NewLine}{output}");
        }
        process.WaitForExit(); // flushes the asynchronous output readers

        string text;
        lock (output)
            text = output.ToString();
        process.ExitCode.Should().Be(0, text);
        return text;
    }

    private static string GetMetadata(string key) =>
        typeof(NetFxConnectorTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value!;
}

/// <summary>A <see cref="FactAttribute"/> that runs only on Windows, where .NET Framework executables can start.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Runs the .NET Framework connector, which needs Windows.";
    }
}
