using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.Threading;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspInterception;
using Reqnroll.IdeSupport.VisualStudio.Extension.StepCodeLens;
using Xunit;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.LspInterception;

/// <summary>
/// <see cref="LspServerConnectionService"/> launches a process, wires
/// <c>Nerdbank.Streams</c> pipes, and starts its eager startup task via
/// <c>ThreadHelper.JoinableTaskFactory</c> from its constructor — all of that requires a VS host
/// and is not unit-testable here (see project convention noted in
/// <c>CodeLensRefreshInterceptorTests</c>). <see cref="LspServerConnectionService.ResolveServerExePath"/>
/// was extracted as a pure static method specifically so the one piece of testable logic (bundled
/// server exe path resolution) has coverage independent of process/VS-host concerns.
/// The start-failure cleanup test uses the internal constructor's launch seams instead:
/// a stand-in <c>cmd.exe</c> for the server and a pipe factory that throws. The relaunch tests use a
/// stand-in <c>sort.exe</c> behind a real pipe (see <c>RelaunchHarness</c>).
/// </summary>
public class LspServerConnectionServiceTests
{
    [Fact]
    public void Resolves_the_server_exe_under_an_LSPServer_subfolder_of_the_extension_assembly()
    {
        var extensionAssemblyLocation = @"C:\ext\Reqnroll.IdeSupport.VisualStudio.Extension.dll";

        var path = LspServerConnectionService.ResolveServerExePath(extensionAssemblyLocation);

        path.Should().Be(@"C:\ext\LSPServer\Reqnroll.IdeSupport.LSP.Server.exe");
    }

    [Fact]
    public void Resolution_is_relative_to_the_assembly_directory_not_the_working_directory()
    {
        var extensionAssemblyLocation = @"D:\some\other\deep\path\Ext.dll";

        var path = LspServerConnectionService.ResolveServerExePath(extensionAssemblyLocation);

        path.Should().Be(@"D:\some\other\deep\path\LSPServer\Reqnroll.IdeSupport.LSP.Server.exe");
    }

    [Fact]
    public void Server_arguments_identify_the_ide_and_set_all_three_logging_dials()
    {
        // The test assembly and the extension assembly share the same build configuration, so the
        // #if DEBUG branch actually taken here is whatever configuration this test itself was
        // compiled under.
#if DEBUG
        LspServerConnectionService.ServerArguments.Should().Be(
            "--ide visualstudio --log-level Verbose --protocol-log-level Info --trace Verbose");
#else
        LspServerConnectionService.ServerArguments.Should().Be(
            "--ide visualstudio --log-level Warning --protocol-log-level Warning --trace Off");
#endif
    }

    [Fact]
    public void Each_server_process_gets_the_client_session_id_and_its_own_server_session_id()
    {
        var serverSessionId = ServerSession.NewId();

        LspServerConnectionService.BuildServerArguments(serverSessionId).Should().Be(
            $"{LspServerConnectionService.ServerArguments} --client-session-id {ClientSession.Id} --server-session-id {serverSessionId}");
    }

    [Fact]
    public void Exit_details_add_the_parsed_crash_report_to_the_process_details()
    {
        var collector = new CrashReportCollector();
        collector.OnLine("Unhandled exception. System.InvalidOperationException: boom");
        collector.OnLine("   at Reqnroll.IdeSupport.X.Y.Run() in C:\\x.cs:line 7");
        var processDetails = new System.Collections.Generic.Dictionary<string, object> { ["ExitCode"] = -532462766 };

        var details = LspServerConnectionService.BuildExitDetails(processDetails, collector.Parse());

        details.Should().Contain("ExitCode", -532462766)
            .And.Contain("CrashKind", "UnhandledException")
            .And.Contain("ExceptionType", "System.InvalidOperationException")
            .And.Contain("StackFrames", "Reqnroll.IdeSupport.X.Y.Run:7");
    }

    [Fact]
    public void Exit_details_without_a_crash_report_are_the_process_details()
    {
        var processDetails = new System.Collections.Generic.Dictionary<string, object> { ["UptimeMs"] = 12L };

        LspServerConnectionService.BuildExitDetails(processDetails, null).Should().BeSameAs(processDetails);
    }

    [Theory]
    // disposed, shutdownObserved, pipeTerminated, expected
    [InlineData(false, false, false, true)]   // process died with the pipe still live: a crash
    [InlineData(false, true, false, false)]   // VS's client sent shutdown first: a normal end
    [InlineData(false, false, true, false)]   // exit already went out (pipe marked terminated): a normal end
    [InlineData(true, false, false, false)]   // we are disposing: our own teardown, not a failure
    public void IsUnexpectedExit_only_flags_a_dead_server_the_client_did_not_ask_to_stop(
        bool disposed, bool shutdownObserved, bool pipeTerminated, bool expected)
    {
        LspServerConnectionService.IsUnexpectedExit(disposed, shutdownObserved, pipeTerminated).Should().Be(expected);
    }

    [Fact]
    public void IsUnexpectedExit_is_false_when_the_pipe_has_already_been_discarded()
    {
        LspServerConnectionService.IsUnexpectedExit(disposed: false, shutdownObserved: false, pipeTerminated: null)
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_start_that_fails_after_the_process_started_stops_the_process_and_releases_its_resources()
    {
        // ThreadHelper.JoinableTaskFactory is null outside a VS host, so the test supplies its own context.
#pragma warning disable VSSDK005 // No VS host here: there is no ThreadHelper singleton to share.
        var joinableTaskFactory = new JoinableTaskContext().Factory;
#pragma warning restore VSSDK005
        var launches = 0;
        Process? watcher = null;
        LspInspectorLogger? inspectorLogger = null;

        var service = new LspServerConnectionService(
            NullLogger<LspServerConnectionService>.Instance,
            NullLoggerFactory.Instance,
            new StepCodeLensState(),
            joinableTaskFactory,
            // Any existing file satisfies the executable-exists check; startProcess ignores it.
            serverExe: typeof(LspServerConnectionServiceTests).Assembly.Location,
            startProcess: psi =>
            {
                launches++;
                // Stand-in server: cmd.exe with redirected stdin waits for input until it is killed.
                psi.FileName  = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                psi.Arguments = "/d /q";
                var process = Process.Start(psi)!;
                // A separate handle, so the test can still observe the process after the service disposes its own.
                watcher = Process.GetProcessById(process.Id);
                return process;
            },
            createInterceptingPipe: (_, sendInterceptors, _, _) =>
            {
                inspectorLogger = sendInterceptors.OfType<LspInspectorLogger>().Single();
                throw new InvalidOperationException("Simulated pipe construction failure.");
            },
            isInspectorLogEnabled: () => true,
            relaunchHold: new ServerRelaunchHold());

        try
        {
            var connection = await service.GetConnectionAsync();
            var retry      = await service.GetConnectionAsync();

            using (new AssertionScope())
            {
                connection.Should().BeNull();
                retry.Should().BeNull();
                launches.Should().Be(1, "a failed launch is still not retried");

                watcher.Should().NotBeNull();
                watcher!.WaitForExit(10_000).Should().BeTrue("the server process started by the failed launch must be stopped");

                service.HoldsServerResources.Should().BeFalse("the failed launch's process, job and inspector log must be released");

                // The inspector log is held open without FileShare.Delete until the logger is disposed.
                inspectorLogger.Should().NotBeNull();
                var deleteInspectorLog = () => File.Delete(inspectorLogger!.LogFilePath);
                deleteInspectorLog.Should().NotThrow("the failed launch's inspector logger must be disposed");
            }
        }
        finally
        {
            service.Dispose();
            try { if (watcher is { HasExited: false }) watcher.Kill(); } catch { /* best-effort */ }
            watcher?.Dispose();
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("off", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("nonsense", false)]
    [InlineData("messages", true)]
    [InlineData("verbose", true)]
    [InlineData("VERBOSE", true)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    public void The_inspector_log_is_on_only_for_a_recognised_enabling_value(string? value, bool expected)
    {
        InspectorLogSetting.IsEnabledValue(value).Should().Be(expected);
    }

    [Fact]
    public void WithInspectorLogger_puts_the_logger_first_and_omits_it_when_absent()
    {
        var other = new ShutdownHandshakeInterceptor(NullLogger<ShutdownHandshakeInterceptor>.Instance);
        var logger = new LspInspectorLogger(Path.Combine(Path.GetTempPath(), $"insp-{Guid.NewGuid():N}.log"), NullLogger<LspInspectorLogger>.Instance);
        try
        {
            LspServerConnectionService.WithInspectorLogger(logger, other).Should().Equal(logger, other);
            LspServerConnectionService.WithInspectorLogger(null, other).Should().Equal(other);
        }
        finally
        {
            logger.Dispose();
            File.Delete(logger.LogFilePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_setting_read_at_server_start_decides_whether_either_pipeline_has_a_logger(bool enabled)
    {
#pragma warning disable VSSDK005 // No VS host here: there is no ThreadHelper singleton to share.
        var joinableTaskFactory = new JoinableTaskContext().Factory;
#pragma warning restore VSSDK005
        Process? watcher = null;
        IReadOnlyList<ILspMessageInterceptor>? sendList = null, receiveList = null;
        LspInspectorLogger? created = null;

        var service = new LspServerConnectionService(
            NullLogger<LspServerConnectionService>.Instance,
            NullLoggerFactory.Instance,
            new StepCodeLensState(),
            joinableTaskFactory,
            serverExe: typeof(LspServerConnectionServiceTests).Assembly.Location,
            startProcess: psi =>
            {
                psi.FileName  = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                psi.Arguments = "/d /q";
                var process = Process.Start(psi)!;
                watcher = Process.GetProcessById(process.Id);
                return process;
            },
            createInterceptingPipe: (_, send, receive, _) =>
            {
                sendList    = send;
                receiveList = receive;
                created     = send.OfType<LspInspectorLogger>().SingleOrDefault();
                throw new InvalidOperationException("Simulated pipe construction failure.");
            },
            isInspectorLogEnabled: () => enabled,
            relaunchHold: new ServerRelaunchHold());

        try
        {
            await service.GetConnectionAsync();

            using (new AssertionScope())
            {
                sendList.Should().NotBeNull();
                receiveList.Should().NotBeNull();
                sendList!.OfType<LspInspectorLogger>().Any().Should().Be(enabled);
                receiveList!.OfType<LspInspectorLogger>().Any().Should().Be(enabled);
                if (enabled)
                    sendList.OfType<LspInspectorLogger>().Single().Should().BeSameAs(receiveList.OfType<LspInspectorLogger>().Single());
            }
        }
        finally
        {
            service.Dispose();
            try { if (watcher is { HasExited: false }) watcher.Kill(); } catch { /* best-effort */ }
            watcher?.Dispose();
            if (created is not null)
                try { File.Delete(created.LogFilePath); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void ReadExit_gives_the_exit_code_and_time_of_an_exited_process_and_nothing_otherwise()
    {
        using var exited = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 7")
        {
            UseShellExecute = false,
            CreateNoWindow  = true,
        })!;
        exited.WaitForExit(10_000).Should().BeTrue();

        var (exitCode, exitTimeUtc) = LspServerConnectionService.ReadExit(exited);

        using (new AssertionScope())
        {
            exitCode.Should().Be(7);
            exitTimeUtc.Should().NotBeNull();
            exitTimeUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
            LspServerConnectionService.ReadExit(null).Should().Be(((int?)null, (DateTime?)null));
        }
    }

    [Fact]
    public async Task A_relaunch_after_the_server_was_terminated_from_outside_waits_for_the_settle_time()
    {
        var settle = TimeSpan.FromMilliseconds(600);
        using var harness = new RelaunchHarness(new ServerRelaunchHold(settle, TimeSpan.FromSeconds(30)));

        (await harness.Service.GetConnectionAsync()).Should().NotBeNull();
        var terminatedAt = harness.TerminateCurrentServer(ServerRelaunchHold.HostTerminatedExitCode);

        var relaunched = await harness.Service.GetConnectionAsync();

        using (new AssertionScope())
        {
            relaunched.Should().NotBeNull("the hold delays the relaunch, it does not refuse it");
            harness.LaunchTimes.Should().HaveCount(2);
            // ExitTime has coarser resolution than Stopwatch, so allow a little slack.
            (harness.LaunchTimes[1] - terminatedAt).Should().BeGreaterThan(settle - TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public async Task A_relaunch_after_an_ordinary_crash_is_not_held()
    {
        using var harness = new RelaunchHarness(new ServerRelaunchHold(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)));

        (await harness.Service.GetConnectionAsync()).Should().NotBeNull();
        harness.TerminateCurrentServer(unchecked((int)0xE0434352));

        var relaunch = harness.Service.GetConnectionAsync();
        var finished = await Task.WhenAny(relaunch, Task.Delay(TimeSpan.FromSeconds(10)));

        using (new AssertionScope())
        {
            finished.Should().BeSameAs(relaunch, "only a host termination or a session end holds a relaunch");
            (await relaunch).Should().NotBeNull();
            harness.LaunchTimes.Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task A_held_relaunch_starts_no_process_when_Visual_Studio_shuts_down_meanwhile()
    {
        var hold = new ServerRelaunchHold(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        using var harness = new RelaunchHarness(hold);

        (await harness.Service.GetConnectionAsync()).Should().NotBeNull();
        hold.OnSessionEnding(DateTime.UtcNow);
        harness.TerminateCurrentServer(ServerRelaunchHold.HostTerminatedExitCode);

        var relaunch = harness.Service.GetConnectionAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        harness.LaunchTimes.Should().HaveCount(1, "the relaunch is still being held");

        harness.Service.Dispose();
        var finished = await Task.WhenAny(relaunch, Task.Delay(TimeSpan.FromSeconds(10)));

        using (new AssertionScope())
        {
            finished.Should().BeSameAs(relaunch, "disposing ends the hold");
            (await relaunch).Should().BeNull();
            harness.LaunchTimes.Should().HaveCount(1, "no process may be started once the service is disposed");
        }
    }

    [Fact]
    public void Without_a_host_termination_or_a_session_end_a_relaunch_is_not_held()
    {
        var hold = new ServerRelaunchHold(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
        var now = new DateTime(2026, 11, 9, 9, 55, 40, DateTimeKind.Utc);

        using (new AssertionScope())
        {
            hold.HoldUntil(previousExitCode: null, previousExitUtc: null, now).Should().BeNull();
            hold.HoldUntil(unchecked((int)0xE0434352), now, now).Should().BeNull();
            hold.HoldUntil(0, now, now).Should().BeNull();
        }
    }

    [Fact]
    public void A_host_terminated_exit_holds_a_relaunch_for_the_settle_time_after_the_exit()
    {
        var hold = new ServerRelaunchHold(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
        var exit = new DateTime(2026, 11, 9, 9, 55, 40, DateTimeKind.Utc);

        using (new AssertionScope())
        {
            hold.HoldUntil(ServerRelaunchHold.HostTerminatedExitCode, exit, exit.AddMilliseconds(100))
                .Should().Be(exit.AddSeconds(3));
            hold.HoldUntil(ServerRelaunchHold.HostTerminatedExitCode, exit, exit.AddSeconds(3)).Should().BeNull();
            // Without an exit time, the settle time counts from now.
            hold.HoldUntil(ServerRelaunchHold.HostTerminatedExitCode, null, exit).Should().Be(exit.AddSeconds(3));
        }
    }

    [Fact]
    public void A_session_end_holds_any_relaunch_and_outlasts_a_shorter_settle_time()
    {
        var hold = new ServerRelaunchHold(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
        var sessionEnding = new DateTime(2026, 11, 9, 9, 55, 40, DateTimeKind.Utc);
        hold.OnSessionEnding(sessionEnding);

        using (new AssertionScope())
        {
            hold.HoldUntil(null, null, sessionEnding.AddSeconds(1)).Should().Be(sessionEnding.AddSeconds(30));
            hold.HoldUntil(ServerRelaunchHold.HostTerminatedExitCode, sessionEnding, sessionEnding.AddSeconds(1))
                .Should().Be(sessionEnding.AddSeconds(30));
            // A cancelled log off does not keep the server down: the hold expires.
            hold.HoldUntil(null, null, sessionEnding.AddSeconds(30)).Should().BeNull();
        }
    }

    /// <summary>
    /// A service whose "server" is <c>sort.exe</c>, which reads stdin silently until it closes, behind a real
    /// <see cref="LspInterceptingPipe"/>, so a launch succeeds and the process can then be ended with a chosen
    /// exit code to drive a relaunch.
    /// </summary>
    private sealed class RelaunchHarness : IDisposable
    {
        private readonly List<Process> _watchers = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public RelaunchHarness(ServerRelaunchHold hold)
        {
#pragma warning disable VSSDK005 // No VS host here: there is no ThreadHelper singleton to share.
            var joinableTaskFactory = new JoinableTaskContext().Factory;
#pragma warning restore VSSDK005
            Service = new LspServerConnectionService(
                NullLogger<LspServerConnectionService>.Instance,
                NullLoggerFactory.Instance,
                new StepCodeLensState(),
                joinableTaskFactory,
                serverExe: typeof(LspServerConnectionServiceTests).Assembly.Location,
                startProcess: psi =>
                {
                    psi.FileName  = Path.Combine(Environment.SystemDirectory, "sort.exe");
                    psi.Arguments = "";
                    var process = Process.Start(psi)!;
                    lock (_watchers)
                    {
                        LaunchTimes.Add(_clock.Elapsed);
                        _watchers.Add(Process.GetProcessById(process.Id));
                    }
                    return process;
                },
                createInterceptingPipe: (serverPipe, send, receive, logger) => new LspInterceptingPipe(serverPipe, send, receive, logger),
                isInspectorLogEnabled: () => false,
                relaunchHold: hold);
        }

        public LspServerConnectionService Service { get; }

        /// <summary>When each server process was started, measured from the harness's creation.</summary>
        public List<TimeSpan> LaunchTimes { get; } = new();

        /// <summary>Ends the newest server process with <paramref name="exitCode"/> and returns when that happened.</summary>
        public TimeSpan TerminateCurrentServer(int exitCode)
        {
            Process current;
            lock (_watchers)
                current = _watchers[_watchers.Count - 1];

            TerminateProcess(current.Handle, unchecked((uint)exitCode)).Should().BeTrue();
            var terminatedAt = _clock.Elapsed;
            current.WaitForExit(10_000).Should().BeTrue();
            current.ExitCode.Should().Be(exitCode);
            return terminatedAt;
        }

        public void Dispose()
        {
            Service.Dispose();
            lock (_watchers)
            {
                foreach (var watcher in _watchers)
                {
                    try { if (!watcher.HasExited) watcher.Kill(); } catch { /* best-effort */ }
                    watcher.Dispose();
                }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr processHandle, uint exitCode);
    }
}
