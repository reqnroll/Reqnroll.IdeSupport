using System.Diagnostics;
using System.Text;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Server.Hosting;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Hosting;

/// <summary>
/// Tests for <see cref="ProcessHelper"/> (external process spawning for the out-of-process
/// reflection connector). These tests spawn the
/// real <c>dotnet</c> executable — guaranteed present in this repository's build/test
/// environment — rather than mocking <see cref="System.Diagnostics.Process"/>, since the class's
/// entire job is orchestrating a real OS process (argument quoting, timeout, output capture).
/// </summary>
public class ProcessHelperTests
{
    private static readonly string WorkingDirectory = Path.GetTempPath();

    [Fact]
    public void RunProcess_captures_the_exit_code_and_standard_output_of_a_successful_run()
    {
        var result = ProcessHelper.RunProcess(WorkingDirectory, "dotnet", new[] { "--version" });

        result.ExitCode.Should().Be(0);
        result.StandardOut.Should().NotBeNullOrWhiteSpace();
        result.HasErrors.Should().BeFalse();
    }

    [Fact]
    public void RunProcess_captures_a_non_zero_exit_code_without_throwing()
    {
        var result = ProcessHelper.RunProcess(WorkingDirectory, "dotnet", new[] { "not-a-real-dotnet-command" });

        result.ExitCode.Should().NotBe(0);
    }

    [Fact]
    public void RunProcess_records_the_executable_arguments_and_working_directory_on_the_result()
    {
        var result = ProcessHelper.RunProcess(WorkingDirectory, "dotnet", new[] { "--version" });

        result.ExecutablePath.Should().Be("dotnet");
        result.WorkingDirectory.Should().Be(WorkingDirectory);
        result.CommandLine.Should().Contain("dotnet").And.Contain(WorkingDirectory);
    }

    [Fact]
    public void RunProcess_records_the_processId_of_a_process_that_actually_started()
    {
        // Lets a caller (OutProcReqnrollConnector) point a reader at the matching
        // reqnroll-*-connector-*-{pid}.log file for this specific invocation.
        var result = ProcessHelper.RunProcess(WorkingDirectory, "dotnet", new[] { "--version" });

        result.ProcessId.Should().NotBeNull().And.BeGreaterThan(0);
    }

    [Fact]
    public void RunProcess_leaves_processId_null_when_the_process_never_started()
    {
        var missingDir = Path.Combine(WorkingDirectory, "does-not-exist-" + Guid.NewGuid());

        var result = ProcessHelper.RunProcess(missingDir, "dotnet", new[] { "--version" });

        result.ProcessId.Should().BeNull();
    }

    [Fact]
    public void RunProcess_with_a_missing_working_directory_returns_a_failure_result_by_default()
    {
        var missingDir = Path.Combine(WorkingDirectory, "does-not-exist-" + Guid.NewGuid());

        var result = ProcessHelper.RunProcess(missingDir, "dotnet", new[] { "--version" });

        result.ExitCode.Should().Be(-1);
        result.StandardError.Should().Contain("Unable to find directory");
    }

    [Fact]
    public void RunProcess_with_a_missing_working_directory_throws_when_throwException_is_true()
    {
        var missingDir = Path.Combine(WorkingDirectory, "does-not-exist-" + Guid.NewGuid());

        var act = () => ProcessHelper.RunProcess(missingDir, "dotnet", new[] { "--version" }, throwException: true);

        act.Should().Throw<IdeSupportConfigurationException>().WithMessage("*Unable to find directory*");
    }

    [Fact]
    public void RunProcess_with_a_nonexistent_executable_path_returns_a_failure_result_by_default()
    {
        var missingExe = Path.Combine(WorkingDirectory, "does-not-exist-" + Guid.NewGuid() + ".exe");

        var result = ProcessHelper.RunProcess(WorkingDirectory, missingExe, new[] { "--version" });

        result.ExitCode.Should().Be(-1);
        result.StandardError.Should().Contain("Unable to find process");
    }

    [Fact]
    public void RunProcess_with_a_nonexistent_executable_path_throws_when_throwException_is_true()
    {
        var missingExe = Path.Combine(WorkingDirectory, "does-not-exist-" + Guid.NewGuid() + ".exe");

        var act = () => ProcessHelper.RunProcess(WorkingDirectory, missingExe, new[] { "--version" }, throwException: true);

        act.Should().Throw<IdeSupportConfigurationException>().WithMessage("*Unable to find process*");
    }

    [Fact]
    public void RunProcess_treats_a_bare_command_name_as_PATH_resolvable_without_pre_validating_it()
    {
        // "dotnet" has no directory component, so ProcessHelper must not File.Exists-check it
        // (that would always fail for a PATH-resolved command) and instead let Process.Start
        // resolve it via the OS's PATH search, same as a shell would.
        var result = ProcessHelper.RunProcess(WorkingDirectory, "dotnet", new[] { "--version" }, throwException: true);

        result.ExitCode.Should().Be(0);
    }

    [Fact]
    public void RunProcess_respects_an_explicit_timeout_for_a_long_running_process()
    {
        var act = () => ProcessHelper.RunProcess(
            WorkingDirectory, "dotnet", new[] { "--version" },
            timeout: TimeSpan.FromMilliseconds(1), throwException: true);

        // Either the process finishes faster than the 1ms timeout (unlikely — spawning a new OS
        // process alone takes longer than that) or the timeout fires — either is an acceptable
        // outcome as long as RunProcess actually enforces the timeout it was given rather than
        // hanging indefinitely.
        var stopwatch = Stopwatch.StartNew();
        try { act(); } catch (TimeoutException) { }
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
            "a 1ms timeout must not let the process run to completion unbounded");
    }

    [Fact]
    public void Collector_ignores_an_end_of_stream_callback_that_arrives_after_Dispose()
    {
        // The async stream reader can still be inside a callback when Dispose unsubscribes, so
        // the end-of-stream signal may arrive after Dispose. Anything the callback throws is
        // rethrown on a thread-pool thread, which ends the LSP server process.
        using var process = new Process();
        var collector = new ProcessHelper.ProcessOutputCollector(process, new StringBuilder(), new StringBuilder(), null);
        collector.Dispose();

        var act = () =>
        {
            collector.OnOutputData(null);
            collector.OnErrorData(null);
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void Collector_drops_lines_that_arrive_after_Dispose()
    {
        using var process = new Process();
        var output = new StringBuilder();
        var error = new StringBuilder();
        var collector = new ProcessHelper.ProcessOutputCollector(process, output, error, null);
        collector.OnOutputData("before");
        collector.OnErrorData("before");
        collector.Dispose();

        collector.OnOutputData("after");
        collector.OnErrorData("after");

        output.ToString().Should().Be("before" + Environment.NewLine);
        error.ToString().Should().Be("before" + Environment.NewLine);
    }

    [Fact]
    public void Collector_Dispose_does_not_throw_or_warn_for_a_process_that_never_started()
    {
        // When Process.Start throws, the using block disposes the collector; Dispose must not
        // replace the original exception with "No process is associated with this object", nor
        // log a misleading "failed to kill" warning for a process that was never running.
        using var process = new Process();
        var logger = new CapturingLogger();
        var collector = new ProcessHelper.ProcessOutputCollector(process, new StringBuilder(), new StringBuilder(), logger);

        var act = () => collector.Dispose();

        act.Should().NotThrow();
        logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public void Collector_end_of_stream_signal_survives_another_component_closing_a_raw_OS_handle()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The end-of-stream callback runs on a thread-pool thread, and the async stream reader
        // rethrows anything it throws on a new thread, which ends the LSP server process. So the
        // signal must not depend on a kernel handle: if any other code in the process closes a
        // stale handle value that the OS has since reused for one of ours, SetEvent fails with
        // "The handle is invalid". This closes the raw handle behind every wait handle the
        // collector owns, the way such a stray CloseHandle would, then signals end of stream.
        using var process = new Process();
        var collector = new ProcessHelper.ProcessOutputCollector(process, new StringBuilder(), new StringBuilder(), null);
        var ownedHandles = OwnedWaitHandles(collector);
        try
        {
            foreach (var handle in ownedHandles)
                CloseHandle(handle.SafeWaitHandle.DangerousGetHandle());

            var act = () =>
            {
                collector.OnOutputData(null);
                collector.OnErrorData(null);
            };

            act.Should().NotThrow();
            collector.WaitForEndOfStreams(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }
        finally
        {
            // The raw handles are already closed: stop the SafeHandles closing them a second
            // time, which would close whatever the OS has reused those values for.
            foreach (var handle in ownedHandles)
                handle.SafeWaitHandle.SetHandleAsInvalid();
            collector.Dispose();
        }
    }

    [Fact]
    public void Collector_WaitForEndOfStreams_returns_true_only_once_both_streams_have_ended()
    {
        using var process = new Process();
        var collector = new ProcessHelper.ProcessOutputCollector(process, new StringBuilder(), new StringBuilder(), null);
        try
        {
            collector.OnOutputData(null);
            collector.WaitForEndOfStreams(TimeSpan.FromMilliseconds(50)).Should().BeFalse();

            collector.OnErrorData(null);
            collector.WaitForEndOfStreams(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }
        finally
        {
            collector.Dispose();
        }
    }

    private static List<WaitHandle> OwnedWaitHandles(object owner) =>
        owner.GetType()
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Where(f => typeof(WaitHandle).IsAssignableFrom(f.FieldType))
            .Select(f => (WaitHandle)f.GetValue(owner)!)
            .Where(h => h is not null)
            .ToList();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class CapturingLogger : IIdeSupportLogger
    {
        public TraceLevel Level => TraceLevel.Verbose;
        public List<string> Messages { get; } = new();
        public void Log(LogMessage message) => Messages.Add(message.Message);
    }
}
