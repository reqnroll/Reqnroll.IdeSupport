using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.Shell;
using Microsoft.Win32;
using Nerdbank.Streams;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.VisualStudio.Extension.Classification;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;
using Reqnroll.IdeSupport.VisualStudio.Extension.StepCodeLens;
using Reqnroll.IdeSupport.VisualStudio.Utilities;

namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspInterception;

/// <summary>
/// Owns the lifetime of the out-of-proc Reqnroll LSP server process and the
/// <see cref="LspInterceptingPipe"/> that sits between it and VS.
/// </summary>
/// <remarks>
/// <para>
/// Registered as a DI singleton (see <c>ExtensionEntrypoint.InitializeServices</c>) and
/// constructor-injected into <see cref="ReqnrollLanguageClient"/>. VS.Extensibility constructs
/// <c>ReqnrollLanguageClient</c> when the extension loads — to read its
/// <c>LanguageServerProviderConfiguration</c> document filter — well before any <c>.feature</c>
/// file is opened. Injecting this service there is enough to trigger process launch and pipe
/// construction immediately, off the document-open path: this class's constructor starts the
/// work eagerly and caches the resulting task, so
/// <see cref="ReqnrollLanguageClient.CreateServerConnectionAsync"/> (invoked later, on first
/// matching document) just awaits an already-in-flight or already-completed task via
/// <see cref="GetConnectionAsync"/> instead of paying launch latency on that path.
/// </para>
/// <para>
/// <b>Fresh pipe per call:</b> VS.Extensibility can call <c>CreateServerConnectionAsync</c> again
/// mid session (confirmed by decompiling VS's own LSP client host: it's by-design extension
/// hot-reload support, not a VS bug). Handing the same, already-in-use <see cref="IDuplexPipe"/> to
/// a second caller corrupts the connection outright —
/// <c>System.InvalidOperationException: Writing is not allowed after writer was completed</c>.
/// <see cref="GetConnectionAsync"/> therefore awaits the same eagerly-started server
/// process/pipe construction (only ever done once), but calls
/// <see cref="LspInterceptingPipe.CreateFreshVsFacingPipe"/> fresh on every invocation, matching
/// every Microsoft sample's <c>CreateServerConnectionAsync</c> implementation (each builds a new
/// local duplex pipe pair per call rather than caching one). See that method's remarks for how the
/// local relay pipe is swapped without disturbing the real, persistent server process connection.
/// </para>
/// </remarks>
internal sealed class LspServerConnectionService : IDisposable
{
    private readonly ILogger<LspServerConnectionService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly StepCodeLensState _stepCodeLensState;
    private readonly DocumentActivationState _activationState = new();

    // Launch seams: production uses the bundled server exe, Process.Start and the real
    // LspInterceptingPipe; tests substitute a harmless process and a pipe factory that throws, to
    // exercise the failure-after-Process.Start path without a real server.
    private readonly Microsoft.VisualStudio.Threading.JoinableTaskFactory _joinableTaskFactory;
    private readonly string _serverExe;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly Func<IDuplexPipe, IReadOnlyList<ILspMessageInterceptor>, IReadOnlyList<ILspMessageInterceptor>, ILogger<LspInterceptingPipe>, LspInterceptingPipe> _createInterceptingPipe;
    private readonly Func<bool> _isInspectorLogEnabled;
    // Holds a relaunch back while Windows or VS may be tearing down; see ServerRelaunchHold.
    private readonly ServerRelaunchHold _relaunchHold;
    // Whether this instance subscribed to SystemEvents.SessionEnding (production only), so Dispose
    // removes the handler from that static event.
    private bool _subscribedToSessionEnding;

    // JoinableTask (not a plain Task) so GetConnectionAsync's await is JTF-aware — avoids the
    // VSTHRD003 "awaiting a foreign task" analyzer error for a task started outside the awaiting
    // method's own async context. StartAsync itself never touches the UI thread.
    // The result is the launched generation's LspInterceptingPipe, not the IDuplexPipe handed to VS
    // — that is still built per call by CreateFreshVsFacingPipe. Returning it from the
    // task rather than only assigning a field matters: a concurrent relaunch can null
    // that field mid-swap, and a caller that read it then would return no connection at all, which
    // disables the provider for the session. GetConnectionAsync validates this result against the
    // current generation instead.
    // Not readonly: a server that VS has ended with `exit` is replaced by a new
    // launch, and this field points at whichever generation's launch is current. Guarded by
    // _startLock.
    private Microsoft.VisualStudio.Threading.JoinableTask<LspInterceptingPipe?> _startTask;
    private readonly object _startLock = new object();
    private int _generation = 1;

    private Process? _serverProcess;
    // The --server-session-id passed to the current generation's process; the server stamps it as SessionId.
    private string? _serverSessionId;
    // Collects the current generation's stderr crash report, if the runtime prints one.
    private CrashReportCollector? _crashCollector;
    // Tracks the current generation's in-flight requests and memory, for its exit event.
    private ServerActivityTracker? _activityTracker;
    private LspInspectorLogger? _inspectorLogger;
    private LspInterceptingPipe? _interceptingPipe;
    private ChildProcessJob? _childJob;
    private ShutdownHandshakeInterceptor? _shutdownHandshakeInterceptor;
    private CodeLensRefreshInterceptor? _codeLensRefreshInterceptor;
    private volatile TelemetryEventInterceptor? _telemetryInterceptor;
    private bool _disposed;

    // Client-originated server-lifecycle telemetry. Holds events raised before
    // TelemetryTransmitter is resolved, which is the normal case for a start failure.
    private readonly ServerLifecycleReporter _lifecycleReporter = new();
    // Highest generation whose unexpected exit has been reported; the process Exited handler and
    // EnsureServerStarted both detect it, and only one may report.
    private int _unexpectedExitReportedGeneration;

    // How long to wait for the server to self-terminate after a graceful `exit` before falling
    // back to Kill(). See Dispose()/ShutdownServerAsync.
    private const int GracefulExitTimeoutMs = 3000;

    // How long to wait for a response to a `shutdown` request we send ourselves, when VS's own
    // client hasn't sent one by the time Dispose() runs. Confirmed empirically that VS's async
    // LSP-client-stop sequence does not reliably send `shutdown`
    // during VsShellUtilities.ShutdownToken-triggered teardown — a full 1000ms passive wait for it
    // never once observed one — so rather than wait on a request that may never arrive, we send it
    // ourselves on the still-live pipe via LspInterceptingPipe.SendRequestToServerAsync.
    private const int ShutdownRequestTimeoutMs = 2000;

    // How long the Exited handler waits for the rest of a dead server's stderr (the runtime's crash report)
    // before reporting the exit with whatever has arrived.
    private static readonly TimeSpan CrashReportDrainTimeout = TimeSpan.FromSeconds(2);

    // How often a held relaunch re-checks whether the service was disposed or the hold was extended.
    private static readonly TimeSpan RelaunchHoldPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Creates the service and immediately kicks off server-process startup on a background
    /// JoinableTask; see the type-level remarks for why this happens eagerly in the constructor.
    /// </summary>
    public LspServerConnectionService(
        ILogger<LspServerConnectionService> logger, ILoggerFactory loggerFactory, StepCodeLensState stepCodeLensState)
        : this(
            logger, loggerFactory, stepCodeLensState,
            ThreadHelper.JoinableTaskFactory,
            ResolveServerExePath(typeof(LspServerConnectionService).Assembly.Location),
            Process.Start,
            (serverPipe, sendInterceptors, receiveInterceptors, pipeLogger) =>
                new LspInterceptingPipe(serverPipe, sendInterceptors, receiveInterceptors, pipeLogger),
            InspectorLogSetting.IsEnabled,
            new ServerRelaunchHold())
    {
        // Windows announces a log off, restart or shut down to applications before it ends their
        // processes; a relaunch made after that would fail to start (see ServerRelaunchHold).
        try
        {
            SystemEvents.SessionEnding += OnSessionEnding;
            _subscribedToSessionEnding = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LspServerConnectionService: could not subscribe to session-ending notifications.");
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _logger.LogInformation(
            "LspServerConnectionService: Windows announced the session is ending ({Reason}); a server relaunch will wait.",
            e.Reason);
        _relaunchHold.OnSessionEnding(DateTime.UtcNow);
    }

    /// <summary>
    /// Creates the service with substitutable launch steps. Only the public
    /// constructor is used by DI; this one exists so tests can fail the start sequence after the
    /// process has been started.
    /// </summary>
    internal LspServerConnectionService(
        ILogger<LspServerConnectionService> logger,
        ILoggerFactory loggerFactory,
        StepCodeLensState stepCodeLensState,
        Microsoft.VisualStudio.Threading.JoinableTaskFactory joinableTaskFactory,
        string serverExe,
        Func<ProcessStartInfo, Process?> startProcess,
        Func<IDuplexPipe, IReadOnlyList<ILspMessageInterceptor>, IReadOnlyList<ILspMessageInterceptor>, ILogger<LspInterceptingPipe>, LspInterceptingPipe> createInterceptingPipe,
        Func<bool> isInspectorLogEnabled,
        ServerRelaunchHold relaunchHold)
    {
        _logger                 = logger                 ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory          = loggerFactory          ?? throw new ArgumentNullException(nameof(loggerFactory));
        _stepCodeLensState      = stepCodeLensState      ?? throw new ArgumentNullException(nameof(stepCodeLensState));
        _joinableTaskFactory    = joinableTaskFactory    ?? throw new ArgumentNullException(nameof(joinableTaskFactory));
        _serverExe              = serverExe              ?? throw new ArgumentNullException(nameof(serverExe));
        _startProcess           = startProcess           ?? throw new ArgumentNullException(nameof(startProcess));
        _createInterceptingPipe = createInterceptingPipe ?? throw new ArgumentNullException(nameof(createInterceptingPipe));
        _isInspectorLogEnabled  = isInspectorLogEnabled  ?? throw new ArgumentNullException(nameof(isInspectorLogEnabled));
        _relaunchHold           = relaunchHold           ?? throw new ArgumentNullException(nameof(relaunchHold));

        _logger.LogInformation("LspServerConnectionService: instance created — starting server eagerly.");

        // Fire off immediately; not awaited here. Consumers (ReqnrollLanguageClient) await
        // GetConnectionAsync() whenever they're ready, which may be well after this completes.
        _startTask = _joinableTaskFactory.RunAsync(() => StartAsync(_generation, previousExit: default, restartReason: null));
    }

    /// <summary>
    /// The intercepting pipe once started; <c>null</c> until the server process and pipe have
    /// been constructed. Used by components (e.g. <see cref="VsProjectEventMonitor"/>) that need
    /// to send notifications directly to the server, bypassing VS.
    /// </summary>
    public LspInterceptingPipe? InterceptingPipe => _interceptingPipe;

    /// <summary>
    /// Whether any of the current generation's server process, job object, inspector log or pipe is
    /// still held. Lets tests check that a failed start released everything.
    /// </summary>
    internal bool HoldsServerResources =>
        _serverProcess is not null || _childJob is not null || _inspectorLogger is not null || _interceptingPipe is not null;

    /// <summary>
    /// Set by <see cref="ReqnrollLanguageClient"/> once the MEF-resolved analytics transmitter is
    /// available (post-init, main thread). Read lazily by <see cref="TelemetryEventInterceptor"/>,
    /// which is constructed before this is known.
    /// </summary>
    public ITelemetryTransmitter? TelemetryTransmitter
    {
        get => _lifecycleReporter.Transmitter;
        // Assigning also flushes any server-lifecycle events raised before it was known,
        // and any server telemetry the interceptor held while waiting for it.
        set
        {
            _lifecycleReporter.Transmitter = value;
            if (value is not null)
                _telemetryInterceptor?.Flush();
        }
    }

    /// <summary>
    /// Set by <see cref="ReqnrollLanguageClient"/> once the project monitor is constructed
    /// (post-init, main thread — requires DTE). Read lazily by
    /// <see cref="ScaffoldTrackingInterceptor"/>, which is constructed before this is known.
    /// </summary>
    public VsProjectEventMonitor? ProjectMonitor { get; set; }

    /// <summary>
    /// Shared with <see cref="VsProjectEventMonitor"/> (constructed later, post-init) so both the
    /// send-pump-driven <see cref="DocumentActivationTrackingInterceptor"/> and the UI-thread
    /// <c>WindowActivated</c> listener observe/update the same per-file activation state
    /// Owned here rather than by either consumer since it must outlive and be
    /// constructed before both.
    /// </summary>
    public DocumentActivationState ActivationState => _activationState;

    /// <summary>
    /// Awaits the (already-started) server process and pipe construction, then hands back a fresh
    /// VS-facing <see cref="IDuplexPipe"/> for this call (see type remarks).
    /// </summary>
    /// <returns>
    /// A new <see cref="IDuplexPipe"/> each call, or <c>null</c> if server startup failed.
    /// </returns>
    public async Task<IDuplexPipe?> GetConnectionAsync()
    {
        // Bounded retry, because a relaunch started by a *concurrent* caller can supersede the
        // generation this call awaited, and neither obvious shortcut is safe: handing back the
        // superseded generation's pipe reintroduces the dead-connection bug this class now exists to
        // prevent, while re-reading the field can catch it momentarily null (mid-relaunch) and return
        // null — which makes ReqnrollLanguageClient set Enabled = false and disable the provider for
        // the rest of the session. So the generation is re-validated under the lock and, if it has
        // been superseded, the call simply tries again against the new one.
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_disposed)
                return null;

            var pipe = await EnsureServerStarted().JoinAsync().ConfigureAwait(false);

            // A launch that failed produces no pipe; that is terminal, exactly as before.
            if (pipe is null)
                return null;

            lock (_startLock)
            {
                if (!_disposed && ReferenceEquals(pipe, _interceptingPipe) && !pipe.ServerTerminated)
                    return pipe.CreateFreshVsFacingPipe();
            }
        }

        _logger.LogWarning(
            "LspServerConnectionService: gave up after {MaxAttempts} attempts — every server generation " +
            "this call observed was superseded before a connection could be handed to VS.", maxAttempts);
        return null;
    }

    /// <summary>
    /// Returns the launch task for a usable server, starting a replacement first if the current one
    /// has gone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// VS ends an LSP session by sending <c>shutdown</c> then <c>exit</c>, and it does that on a
    /// <b>solution close</b>, not only at IDE shutdown. Those messages reach the real server, which
    /// obeys and terminates. VS then opens a fresh session against the new solution — a new
    /// <c>CreateServerConnectionAsync</c> call followed by a fresh <c>initialize</c>. Before this,
    /// that call was handed a new VS-facing pipe over the dead process's stdio, VS's
    /// <c>initialize</c> went unanswered forever, and every later request hung until its own
    /// cancellation token tripped: no LSP service again for the rest of the IDE session, whatever
    /// the user reopened.
    /// </para>
    /// <para>
    /// A new session therefore gets a new server process. That is also what the protocol expects —
    /// <c>initialize</c> is specified to happen exactly once per server lifetime, so re-initializing
    /// a surviving server was never an option, and a fresh process is the only thing that correctly
    /// discards the previous solution's project/binding registries too.
    /// </para>
    /// <para>
    /// The trigger is deliberately "the previous session was terminated", not "VS called
    /// <c>CreateServerConnectionAsync</c> again". VS also makes that call mid-session for extension
    /// hot-reload without any solution change, and relaunching a healthy server on
    /// every call would thrash; in that case the live server is reused exactly as before, with only
    /// a fresh VS-facing pipe.
    /// </para>
    /// </remarks>
    private Microsoft.VisualStudio.Threading.JoinableTask<LspInterceptingPipe?> EnsureServerStarted()
    {
        lock (_startLock)
        {
            // Re-checked here, not just in GetConnectionAsync: a caller that passed that check just
            // before Dispose ran would otherwise launch a replacement server nothing will ever shut
            // down, since Dispose has already captured and cleared the fields it tears down.
            if (_disposed || !IsCurrentServerDead())
                return _startTask;

            var previousGeneration = _generation;
            // Evaluated before DiscardDeadGeneration nulls the interceptors it reads. A server VS ended
            // with shutdown+exit is a normal session turnover, not a failure.
            var wasUnexpected = IsUnexpectedExit(
                _disposed, _shutdownHandshakeInterceptor?.ShutdownObserved ?? false, _interceptingPipe?.ServerTerminated);
            if (wasUnexpected)
                ReportUnexpectedExit(
                    previousGeneration,
                    DescribeExitedServer(_serverProcess, _serverSessionId, _activityTracker),
                    _crashCollector);
            // Read before DiscardDeadGeneration releases the process: decides whether the relaunch waits.
            var previousExit = ReadExit(_serverProcess);
            DiscardDeadGeneration();
            _generation++;
            var restartReason = wasUnexpected || _unexpectedExitReportedGeneration == previousGeneration
                ? ServerFailureReason.ProcessExited
                : ServerFailureReason.SessionEnded;

            _logger.LogInformation(
                "LspServerConnectionService: server generation #{Previous} is gone (VS ended the LSP session, " +
                "or the process exited); launching generation #{Next} for the new session, because a server " +
                "process serves only one LSP session.",
                previousGeneration, _generation);

            // The previous generation's server knew the previous solution's documents; the new one
            // starts empty and VS will re-open documents against it.
            _activationState.Reset();

            var generation = _generation;
            _startTask = _joinableTaskFactory.RunAsync(() => StartAsync(generation, previousExit, restartReason));
            return _startTask;
        }
    }

    /// <summary>The exit code and UTC exit time of a server process that has exited; both null otherwise. Never throws.</summary>
    internal static (int? ExitCode, DateTime? ExitTimeUtc) ReadExit(Process? process)
    {
        if (process is null)
            return default;

        try
        {
            return process.HasExited ? (process.ExitCode, process.ExitTime.ToUniversalTime()) : default;
        }
        catch (Exception)
        {
            // No process associated any more, or access denied: nothing to go on.
            return default;
        }
    }

    /// <summary>
    /// Waits out <see cref="ServerRelaunchHold"/> before a launch. Returns <see langword="false"/> when the
    /// service was disposed meanwhile, in which case nothing may be started.
    /// </summary>
    private async Task<bool> WaitOutRelaunchHoldAsync(int generation, (int? ExitCode, DateTime? ExitTimeUtc) previousExit)
    {
        var announced = false;
        while (true)
        {
            if (_disposed)
            {
                if (announced)
                    _logger.LogInformation(
                        "LspServerConnectionService: Visual Studio shut down while server generation #{Generation} was " +
                        "waiting to launch; not starting it.", generation);
                return false;
            }

            var now = DateTime.UtcNow;
            var until = _relaunchHold.HoldUntil(previousExit.ExitCode, previousExit.ExitTimeUtc, now);
            if (until is null)
                return true;

            if (!announced)
            {
                announced = true;
                _logger.LogInformation(
                    "LspServerConnectionService: holding the launch of server generation #{Generation} for up to {HoldMs}ms " +
                    "(previous exit code {ExitCode}): Windows or Visual Studio may be shutting down, and a process started " +
                    "then fails to initialise.",
                    generation, (long)(until.Value - now).TotalMilliseconds, previousExit.ExitCode);
            }

            var wait = until.Value - now;
            await Task.Delay(wait < RelaunchHoldPollInterval ? wait : RelaunchHoldPollInterval).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the server for the current generation is gone and a replacement is needed.
    /// </summary>
    /// <remarks>
    /// A launch still in flight is not dead — <see cref="GetConnectionAsync"/> simply awaits it. A
    /// launch that already failed is not "dead" either: it never produced a server, so it is left
    /// alone rather than retried on every call, preserving the pre-existing behaviour where a
    /// missing or unstartable server executable fails once and disables the provider.
    /// </remarks>
    private bool IsCurrentServerDead()
    {
        if (!_startTask.IsCompleted)
            return false;

        var pipe = _interceptingPipe;
        if (pipe is null)
            return false;

        if (pipe.ServerTerminated)
            return true;

        try
        {
            return _serverProcess is null || _serverProcess.HasExited;
        }
        catch (InvalidOperationException)
        {
            // No process associated with the object any more — treat as gone.
            return true;
        }
    }

    /// <summary>
    /// Releases the current generation's pipe, inspector log, process handle and job object so a
    /// replacement can be launched. Called under <see cref="_startLock"/>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Dispose"/> this runs no <c>shutdown</c>/<c>exit</c> negotiation: it is only
    /// reached when the server is already terminating or gone, so there is nothing left to negotiate
    /// with. The wait-then-kill tail still runs on the thread pool, since the process may be a
    /// few milliseconds from exiting and this method holds a lock.
    /// </remarks>
    private void DiscardDeadGeneration()
    {
        var interceptingPipe = _interceptingPipe;
        var inspectorLogger  = _inspectorLogger;
        var serverProcess    = _serverProcess;
        var childJob         = _childJob;

        // Releases anything still awaiting this server. Already true for the `exit` path (the send
        // pump marks it as the notification goes out), but not when the process died on its own —
        // a crash leaves callers waiting on responses that can never arrive.
        interceptingPipe?.MarkServerTerminated("its generation is being discarded");

        _codeLensRefreshInterceptor?.Dispose();
        _codeLensRefreshInterceptor   = null;
        _shutdownHandshakeInterceptor = null;
        _interceptingPipe             = null;
        _inspectorLogger              = null;
        _serverProcess                = null;
        _childJob                     = null;

        FireAndForgetExtensions.FireAndForget(
            () => DiscardServerAsync(interceptingPipe, serverProcess, inspectorLogger, childJob),
            _logger, nameof(DiscardServerAsync));
    }

    /// <summary>Disposes a dead generation's resources, killing the process if it has not finished exiting.</summary>
    private Task DiscardServerAsync(
        LspInterceptingPipe? interceptingPipe,
        Process? serverProcess,
        LspInspectorLogger? inspectorLogger,
        ChildProcessJob? childJob)
    {
        try
        {
            interceptingPipe?.Dispose();
            inspectorLogger?.Dispose();

            if (serverProcess is not null && !serverProcess.WaitForExit(GracefulExitTimeoutMs))
            {
                _logger.LogWarning(
                    "LspServerConnectionService: replaced server (PID {ProcessId}) had not exited {TimeoutMs}ms " +
                    "after being asked to; killing.", serverProcess.Id, GracefulExitTimeoutMs);
                try { serverProcess.Kill(); } catch { /* best-effort */ }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LspServerConnectionService: discarding the replaced server generation threw.");
        }
        finally
        {
            serverProcess?.Dispose();
            childJob?.Dispose();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether a server process that is gone ended without the client having asked it to: the connection
    /// service is not shutting down, no LSP <c>shutdown</c> was observed and the pipe was not yet marked
    /// terminated (it is marked as the <c>exit</c> notification goes out). <paramref name="pipeTerminated"/>
    /// is <see langword="null"/> when there is no pipe (already discarded), which is never unexpected.
    /// </summary>
    internal static bool IsUnexpectedExit(bool disposed, bool shutdownObserved, bool? pipeTerminated) =>
        !disposed && !shutdownObserved && pipeTerminated == false;

    /// <summary>Reports that the server process started but VS's LSP initialize handshake with it failed.</summary>
    internal void ReportHandshakeFailed() =>
        _lifecycleReporter.Report(
            TelemetryEvents.ServerProcessStartFailed, ServerFailureReason.StartFailed, _generation,
            ServerLifecycleTelemetry.DescribeProcess(_serverProcess, _serverSessionId, DateTime.Now));

    private void ReportUnexpectedExit(
        int generation, IReadOnlyDictionary<string, object> processDetails, CrashReportCollector? crashCollector)
    {
        // Interlocked max-style guard: only the first detector for a generation reports.
        int seen;
        do
        {
            seen = Volatile.Read(ref _unexpectedExitReportedGeneration);
            if (seen >= generation)
                return;
        }
        while (Interlocked.CompareExchange(ref _unexpectedExitReportedGeneration, generation, seen) != seen);

        _lifecycleReporter.Report(
            TelemetryEvents.ServerProcessExitedUnexpectedly, ServerFailureReason.ProcessExited, generation,
            BuildExitDetails(processDetails, crashCollector?.Parse()));
    }

    /// <summary>
    /// The process details (<see cref="ServerLifecycleTelemetry.DescribeProcess"/>) plus what the server was
    /// doing (<see cref="ServerActivityTracker.Describe"/>), read together before anything can dispose the process.
    /// </summary>
    private static IReadOnlyDictionary<string, object> DescribeExitedServer(
        Process? serverProcess, string? serverSessionId, ServerActivityTracker? activityTracker)
    {
        var now = DateTime.Now;
        var details = new Dictionary<string, object>();
        foreach (var pair in ServerLifecycleTelemetry.DescribeProcess(serverProcess, serverSessionId, now))
            details[pair.Key] = pair.Value;
        if (activityTracker is not null)
        {
            foreach (var pair in activityTracker.Describe(now))
                details[pair.Key] = pair.Value;
        }
        return details;
    }

    /// <summary>
    /// The exit event's details: the process details plus, when the runtime printed one to stderr, the parsed
    /// crash report (already reduced to telemetry-safe values by <see cref="CrashReportParser"/>).
    /// </summary>
    internal static IReadOnlyDictionary<string, object> BuildExitDetails(
        IReadOnlyDictionary<string, object> processDetails, CrashReport? crashReport)
    {
        if (crashReport is null)
            return processDetails;

        var details = new Dictionary<string, object>();
        foreach (var pair in processDetails)
            details[pair.Key] = pair.Value;
        foreach (var pair in crashReport.ToProperties())
            details[pair.Key] = pair.Value;
        return details;
    }

    /// <summary>
    /// Resolves the bundled LSP server executable path relative to the extension assembly's own
    /// location. Pure/deterministic — extracted so the path-building logic is unit-testable
    /// without touching <see cref="Process"/> or <see cref="ThreadHelper"/>.
    /// </summary>
    internal static string ResolveServerExePath(string extensionAssemblyLocation)
        => Path.Combine(
            Path.GetDirectoryName(extensionAssemblyLocation)!,
            "LSPServer",
            "Reqnroll.IdeSupport.LSP.Server.exe");

    /// <summary>
    /// The command-line arguments passed to the LSP server process: <c>--ide</c> selects the
    /// semantic token profile; <c>--log-level</c>, <c>--protocol-log-level</c>, and <c>--trace</c>
    /// set the server's own file logging, OmniSharp's internal diagnostics, and the LSP
    /// <c>$/logTrace</c> level respectively, rather than letting the server fall back to its own
    /// defaults independently. A DEBUG build of this extension (a developer F5-ing the extension
    /// project, not an installed VSIX) asks for the chattiest reasonable defaults across all three;
    /// a RELEASE build — what real users run — asks for quiet ones, since VS itself has no UI for
    /// a user to raise these afterward (unlike VS Code's <c>reqnroll.trace.server</c> setting).
    /// Extracted as a constant so it's unit-testable without spawning a process.
    /// </summary>
    internal const string ServerArguments =
#if DEBUG
        "--ide visualstudio --log-level Verbose --protocol-log-level Info --trace Verbose";
#else
        "--ide visualstudio --log-level Warning --protocol-log-level Warning --trace Off";
#endif

    /// <summary>
    /// The full command line for one server process: <see cref="ServerArguments"/>, this IDE session's
    /// <c>--client-session-id</c> and the process's own <c>--server-session-id</c>.
    /// </summary>
    internal static string BuildServerArguments(string serverSessionId) =>
        $"{ServerArguments} {ClientSession.ServerArgumentName} {ClientSession.Id} {ServerSession.ServerArgumentName} {serverSessionId}";

    /// <param name="generation">The generation being launched.</param>
    /// <param name="previousExit">How the previous generation's process ended, for a relaunch.</param>
    /// <param name="restartReason">
    /// The <c>Reason</c> of the <see cref="TelemetryEvents.ServerProcessRestarted"/> event for a relaunch, sent
    /// once the relaunch actually goes ahead; <see langword="null"/> for the initial start.
    /// </param>
    private async Task<LspInterceptingPipe?> StartAsync(
        int generation, (int? ExitCode, DateTime? ExitTimeUtc) previousExit, string? restartReason)
    {
        if (!await WaitOutRelaunchHoldAsync(generation, previousExit).ConfigureAwait(false))
            return null;

        if (restartReason is not null)
            _lifecycleReporter.Report(TelemetryEvents.ServerProcessRestarted, restartReason, generation);

        var serverExe = _serverExe;

        _logger.LogInformation(
            "LspServerConnectionService: starting server (generation #{Generation}). Server exe path: {ServerExe}",
            generation, serverExe);

        if (!File.Exists(serverExe))
        {
            _logger.LogError("LspServerConnectionService: server executable not found at {ServerExe}.", serverExe);
            _lifecycleReporter.Report(TelemetryEvents.ServerProcessStartFailed, ServerFailureReason.ExecutableNotFound, generation);
            return null;
        }

        // A fresh id per process, so each generation's exit or failed start joins to its own server events.
        var serverSessionId = ServerSession.NewId();
        _serverSessionId = serverSessionId;
        // Telemetry is held per server session: this process must report a Reqnroll project itself
        // (for example after a solution swap) before anything but errors is sent again.
        ReqnrollProjectTelemetryGate.Shared.Reset();
        // Keeps whatever crash report the runtime prints to this process's stderr as it dies.
        var crashCollector = new CrashReportCollector();
        _crashCollector = crashCollector;

        try
        {
            var psi = new ProcessStartInfo(serverExe)
            {
                UseShellExecute        = false,
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
                Arguments              = BuildServerArguments(serverSessionId),
            };

            _serverProcess = _startProcess(psi)
                ?? throw new InvalidOperationException("Process.Start returned null.");

            // What this process is doing (requests awaiting a response, memory), for the exit event if it dies.
            // Registered on both interceptor pipelines below.
            var activityTracker = new ServerActivityTracker(_serverProcess);
            _activityTracker = activityTracker;

            // Fire-and-forget: pushes project/discovery data to the server's preload side
            // channel as soon as the solution is loaded, well before VS's own initialize
            // handshake (and hence CreateServerConnectionAsync) may happen. Must not be awaited
            // here — it can take up to ~60s (waiting for solution load) and must not delay
            // returning the pipe to VS. See LspProjectPreloadPusher's remarks.
            _ = LspProjectPreloadPusher.PushAsync(_serverProcess.Id, _logger, CancellationToken.None);

            // Assign to a kill-on-close Job Object so the server is terminated by the OS
            // when this VS process exits, even if Dispose is never called.
            try
            {
                _childJob = new ChildProcessJob();
                _childJob.AddProcess(_serverProcess);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LspServerConnectionService: could not assign server to Job Object.");
            }

            _serverProcess.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    _logger.LogWarning("LSPServer stderr: {StdErr}", e.Data);
                // Null marks the end of the stream, which the Exited handler below waits for.
                crashCollector.OnLine(e.Data);
            };
            _serverProcess.BeginErrorReadLine();

            // Detect a crash when it happens rather than only when VS next asks for a connection;
            // a dead server cannot report itself, so the client does.
            var startedProcess = _serverProcess;
            startedProcess.EnableRaisingEvents = true;
            startedProcess.Exited += (_, _) =>
            {
                if (!IsUnexpectedExit(_disposed, _shutdownHandshakeInterceptor?.ShutdownObserved ?? false, _interceptingPipe?.ServerTerminated)
                    || !ReferenceEquals(startedProcess, _serverProcess))
                    return;

                // Read before waiting: a relaunch during the wait discards and disposes the process.
                var processDetails = DescribeExitedServer(startedProcess, serverSessionId, activityTracker);

                // Exited can be raised before the last stderr lines have been read; the crash report is the
                // last thing the runtime writes. Bounded, because a child process that inherited the handle can
                // keep the stream open after the server itself is gone.
                crashCollector.WaitForEnd(CrashReportDrainTimeout);
                ReportUnexpectedExit(generation, processDetails, crashCollector);
            };

            _logger.LogInformation("LspServerConnectionService: server process started (PID {ProcessId}).", _serverProcess.Id);

            IDuplexPipe rawPipe = new DuplexPipe(
                _serverProcess.StandardOutput.BaseStream.UsePipeReader(),
                _serverProcess.StandardInput.BaseStream.UsePipeWriter());

            // The LSP Inspector log is opt-in: when off, no logger exists and no file is created.
            if (_isInspectorLogEnabled())
            {
                var logFile = Path.Combine(ReqnrollLogPaths.ResolveLogDirectory(), $"reqnroll-vs-inspector-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                _logger.LogInformation(
                    "LspServerConnectionService: inspector log enabled by {Setting}: {LogFile}",
                    InspectorLogSetting.EnvironmentVariable, logFile);
                _inspectorLogger = new LspInspectorLogger(logFile, _loggerFactory.CreateLogger<LspInspectorLogger>());
            }

            // Observes semanticTokens traffic (both directions) and caches the decoded tokens so the
            // editor classifier can colour .feature files with Reqnroll's custom classifications,
            // bypassing VS's fixed built-in token-type→classification table. One instance is shared
            // by both pipelines so it sees requests (VS→Server) and their responses (Server→VS).
            // Drops didOpen/didChange/didClose for shadow documents under %TEMP% or a
            // copilot-named path before any other interceptor — or the server
            // itself — ever sees them.
            var shadowDocumentFilterInterceptor = new ShadowDocumentFilterInterceptor(
                _loggerFactory.CreateLogger<ShadowDocumentFilterInterceptor>());

            var semanticTokensInterceptor = new SemanticTokensClassificationInterceptor(
                SemanticTokenClassificationStore.Instance, _loggerFactory.CreateLogger<SemanticTokensClassificationInterceptor>());

            // Tracks .cs files created by the scaffold code action and injects a
            // reqnroll/projectFiles delta before the server sees textDocument/didOpen.
            // Uses a lazy reference because ProjectMonitor is set well after the pipe exists.
            var scaffoldInterceptor = new ScaffoldTrackingInterceptor(
                () => ProjectMonitor, _loggerFactory.CreateLogger<ScaffoldTrackingInterceptor>());

            // Watches the server's reqnroll/refreshCodeLens push and invalidates the C# code
            // lenses so VS re-queries updated usage/match counts after a binding edit or build.
            _codeLensRefreshInterceptor = new CodeLensRefreshInterceptor(
                _stepCodeLensState, _loggerFactory.CreateLogger<CodeLensRefreshInterceptor>());

            // Watches the server's reqnroll/testOutcomes/changed push (LSP-server outcome pipeline
            // refactor) and refreshes the Run CodeLens taggers.
            var testOutcomesChangedInterceptor = new TestOutcomesChangedInterceptor(
                _loggerFactory.CreateLogger<TestOutcomesChangedInterceptor>());

            // Writes the server's reqnroll/logMessage (problems the user can act on, such as a
            // failed binding discovery) to the "Reqnroll" Output Window pane.
            var serverLogMessageInterceptor = new ServerLogMessageInterceptor();

            // Puts the text of the server's reqnroll/copyToClipboard (a picked "Copy step
            // definition(s) to clipboard" quick fix) on the clipboard.
            var copyToClipboardInterceptor = new CopyToClipboardInterceptor();

            // Shows the server's reqnroll/renameNotApplied: the rename edit it pushed after
            // answering the rename request was rejected, so the step was not renamed.
            var renameNotAppliedInterceptor = new RenameNotAppliedInterceptor(
                _loggerFactory.CreateLogger<RenameNotAppliedInterceptor>());

            // Holds back a server-pushed workspace/applyEdit that changes read-only files until
            // source control has been asked; refused, the server is answered applied: false instead.
            // Bound to this generation's pipe, set just below once it exists, so a held-back edit is
            // never forwarded to, or answered on, a later server's connection.
            LspInterceptingPipe? generationPipe = null;
            var sourceControlEditCheckInterceptor = new SourceControlEditCheckInterceptor(
                _loggerFactory.CreateLogger<SourceControlEditCheckInterceptor>(),
                VsUtils.QueryEditFilesAsync,
                (body, ct) => generationPipe?.SendToVsAsync(body, ct) ?? Task.FromResult(false),
                (id, result, ct) => generationPipe?.SendResponseToServerAsync(id, result, ct) ?? Task.FromResult(false));

            // Opens the Reqnroll-project telemetry gate on the server's reqnroll/reqnrollProjectDetected,
            // releasing the telemetry held while the solution was not known to use Reqnroll.
            var projectDetectedInterceptor = new ReqnrollProjectDetectedInterceptor();

            // Drives DocumentActivationState's didOpen/didClose transitions and, in
            // the activation-before-open case, sends reqnroll/documentActivated itself right
            // after re-forwarding didOpen. Uses a lazy reference for the same reason as above:
            // this pipe doesn't exist yet at the point the interceptor is constructed.
            var documentActivationInterceptor = new DocumentActivationTrackingInterceptor(
                _activationState, () => _interceptingPipe, _loggerFactory.CreateLogger<DocumentActivationTrackingInterceptor>());

            // Watches the shutdown request/response handshake so Dispose() knows whether a
            // graceful `exit` is safe to request instead of killing the process outright.
            _shutdownHandshakeInterceptor = new ShutdownHandshakeInterceptor(
                _loggerFactory.CreateLogger<ShutdownHandshakeInterceptor>());

            // Send pipeline:   VS → [(logger, when enabled), activity, shadowDocumentFilter, semanticTokens, scaffold, documentActivation, shutdownHandshake] → Server
            // Receive pipeline: Server → [(logger, when enabled), activity, semanticTokens, scaffold, codeLensRefresh, testOutcomesChanged, serverLogMessage, copyToClipboard, renameNotApplied, sourceControlEditCheck, projectDetected, shutdownHandshake, telemetry] → VS
            // activity is on both pipelines: send records each request, receive removes it on its response.
            // codeLensRefresh is receive-only: it acts solely on the server's reqnroll/refreshCodeLens
            // push. It is not on the send pipeline: invalidating per .cs didChange would have VS
            // reactivate the language client on every edit (a second CreateServerConnectionAsync),
            // so the debounced, server-pushed signal is the only trigger.
            // shutdownHandshake is on both pipelines: send captures the outgoing shutdown request id;
            // receive watches for the matching response.
            // The logger, when present, goes first so it records a message before any interceptor consumes it.
            var sendInterceptors = WithInspectorLogger(_inspectorLogger,
                activityTracker, shadowDocumentFilterInterceptor, semanticTokensInterceptor, scaffoldInterceptor, documentActivationInterceptor, _shutdownHandshakeInterceptor);

            // Telemetry interceptor: lazy reference because TelemetryTransmitter is resolved
            // from MEF on the main thread during OnServerInitializationResultAsync.
            // It holds events (bounded, TTL) until the transmitter resolves; the TelemetryTransmitter setter flushes it.
            var telemetryInterceptor = new TelemetryEventInterceptor(
                () => TelemetryTransmitter, _loggerFactory.CreateLogger<TelemetryEventInterceptor>());
            _telemetryInterceptor = telemetryInterceptor;
            var receiveInterceptors = WithInspectorLogger(_inspectorLogger,
                activityTracker, semanticTokensInterceptor, scaffoldInterceptor, _codeLensRefreshInterceptor, testOutcomesChangedInterceptor, serverLogMessageInterceptor, copyToClipboardInterceptor, renameNotAppliedInterceptor, sourceControlEditCheckInterceptor, projectDetectedInterceptor, _shutdownHandshakeInterceptor, telemetryInterceptor);

            _interceptingPipe = _createInterceptingPipe(
                rawPipe, sendInterceptors, receiveInterceptors, _loggerFactory.CreateLogger<LspInterceptingPipe>());
            generationPipe = _interceptingPipe;
            // Pass CancellationToken.None: the pumps must live for the entire connection
            // lifetime, not just for the duration of this async creation call. The pipe's
            // own internal CTS (cancelled in Dispose) provides the shutdown signal.
            await _interceptingPipe.StartAsync(CancellationToken.None).ConfigureAwait(false);

            return _interceptingPipe;
        }
        catch (Exception ex)
        {
            // Read before ReleaseFailedStart kills and disposes the process.
            var details = ServerLifecycleTelemetry.DescribeProcess(_serverProcess, serverSessionId, DateTime.Now);
            ReleaseFailedStart();
            _logger.LogError(ex, "LspServerConnectionService: failed to start server; any server process it had started was stopped.");
            _lifecycleReporter.Report(TelemetryEvents.ServerProcessStartFailed, ServerFailureReason.StartFailed, generation, details);
            return null;
        }
    }

    /// <summary>The interceptor list, with the inspector logger first when there is one.</summary>
    internal static ILspMessageInterceptor[] WithInspectorLogger(
        ILspMessageInterceptor? inspectorLogger, params ILspMessageInterceptor[] interceptors) =>
        inspectorLogger is null ? interceptors : [inspectorLogger, .. interceptors];

    /// <summary>
    /// Stops the server process a failed <see cref="StartAsync"/> may already have started, and
    /// releases its job object, inspector log and pipe.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this, a failure after <c>Process.Start</c> left the fields assigned and the server
    /// running with an open stdin until VS exited and the kill-on-close job reaped it: a failed
    /// launch produces no pipe, so <see cref="IsCurrentServerDead"/> never treats it as dead and
    /// nothing else would ever discard it.
    /// </para>
    /// <para>
    /// Each resource is released in its own try/catch so one failure cannot leak the rest, and
    /// nothing here throws: it runs inside <see cref="StartAsync"/>'s own catch. No graceful
    /// <c>shutdown</c>/<c>exit</c> is attempted — the server never got a working connection — so
    /// the process is killed outright, before the job is closed. The fields are cleared, matching
    /// <see cref="DiscardDeadGeneration"/>; a failed launch is still not retried (see
    /// <see cref="IsCurrentServerDead"/>).
    /// </para>
    /// </remarks>
    private void ReleaseFailedStart()
    {
        LspInterceptingPipe? interceptingPipe;
        LspInspectorLogger? inspectorLogger;
        Process? serverProcess;
        ChildProcessJob? childJob;
        CodeLensRefreshInterceptor? codeLensRefreshInterceptor;

        lock (_startLock)
        {
            interceptingPipe           = _interceptingPipe;
            inspectorLogger            = _inspectorLogger;
            serverProcess              = _serverProcess;
            childJob                   = _childJob;
            codeLensRefreshInterceptor = _codeLensRefreshInterceptor;

            _codeLensRefreshInterceptor   = null;
            _shutdownHandshakeInterceptor = null;
            _interceptingPipe             = null;
            _inspectorLogger              = null;
            _serverProcess                = null;
            _childJob                     = null;
        }

        try { interceptingPipe?.Dispose(); } catch { /* best-effort */ }
        try { inspectorLogger?.Dispose(); } catch { /* best-effort */ }
        try { codeLensRefreshInterceptor?.Dispose(); } catch { /* best-effort */ }
        try
        {
            if (serverProcess is not null && !serverProcess.HasExited)
                serverProcess.Kill();
        }
        catch { /* best-effort: already exited, or no longer accessible */ }
        try { serverProcess?.Dispose(); } catch { /* best-effort */ }
        // Closing the job's last handle also kills the process (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE),
        // which covers a Kill() that failed above.
        try { childJob?.Dispose(); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Begins asynchronous, best-effort teardown of the server process and intercepting pipe.
    /// Returns immediately; the actual shutdown work runs on the thread pool (see remarks).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logger.LogInformation("LspServerConnectionService: disposing — shutting down server connection.");

        if (_subscribedToSessionEnding)
        {
            _subscribedToSessionEnding = false;
            try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { /* best-effort */ }
        }

        // ProjectMonitor is disposed by ReqnrollLanguageClient.Dispose (UI-thread-bound, COM event
        // unsubscription) whenever the provider deactivates — not here, since this service's Dispose
        // may run off the UI thread at extension unload and VsProjectEventMonitor.Dispose() asserts
        // ThreadHelper.ThrowIfNotOnUIThread(). It is set to null there too.

        var shutdownHandshakeInterceptor = _shutdownHandshakeInterceptor;
        var interceptingPipe             = _interceptingPipe;
        var inspectorLogger              = _inspectorLogger;
        var serverProcess                = _serverProcess;
        var childJob                     = _childJob;

        // Stops the pending debounce timer so a queued CodeLens invalidation can't fire against
        // torn-down state after the connection is gone.
        _codeLensRefreshInterceptor?.Dispose();
        _codeLensRefreshInterceptor = null;

        _interceptingPipe = null;
        _inspectorLogger  = null;
        _serverProcess    = null;
        _childJob         = null;

        // Dispose() may run on VS's UI thread (see ReqnrollLanguageClient.Dispose()'s
        // ThreadHelper.ThrowIfNotOnUIThread()), so the graceful-exit-then-kill sequence below must
        // not be awaited here — Task.Run hands it to the thread pool so nothing runs synchronously
        // on the caller's thread. Dispose() keeps returning immediately, as before. ChildProcessJob
        // remains the safety net for VS itself terminating early.
        FireAndForgetExtensions.FireAndForget(
            () => ShutdownServerAsync(shutdownHandshakeInterceptor, interceptingPipe, serverProcess, inspectorLogger, childJob),
            _logger, nameof(ShutdownServerAsync));
    }

    /// <summary>
    /// Terminates the server process, preferring a graceful <c>shutdown</c>/<c>exit</c> negotiation
    /// over a hard <c>Kill()</c>. Uses the handshake already observed on this connection if VS's own
    /// client sent one; otherwise initiates <c>shutdown</c> itself, since VS's client cannot be
    /// relied on to do so during this teardown path.
    /// </summary>
    private async Task ShutdownServerAsync(
        ShutdownHandshakeInterceptor? shutdownHandshakeInterceptor,
        LspInterceptingPipe? interceptingPipe,
        Process? serverProcess,
        LspInspectorLogger? inspectorLogger,
        ChildProcessJob? childJob)
    {
        try
        {
            var shutdownObserved = shutdownHandshakeInterceptor?.ShutdownObserved ?? false;

            // VS's own client did not send `shutdown` on this connection. Rather than wait on a
            // request that's been confirmed not to arrive, send it ourselves on the still-live
            // pipe — we're a legitimate LSP client from the server's point of view — and treat any
            // response (success or error) as license to proceed to `exit`, per the LSP spec.
            if (!shutdownObserved && interceptingPipe is not null)
            {
                _logger.LogInformation(
                    "LspServerConnectionService: shutdown not observed from VS's client — sending our own shutdown request.");

                using var shutdownCts = new CancellationTokenSource(ShutdownRequestTimeoutMs);
                await interceptingPipe.SendRequestToServerAsync("shutdown", null, shutdownCts.Token)
                    .ConfigureAwait(false);

                if (shutdownCts.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "LspServerConnectionService: our own shutdown request did not receive a response within {TimeoutMs}ms; falling back to Kill().",
                        ShutdownRequestTimeoutMs);
                }
                else
                {
                    shutdownObserved = true;
                    _logger.LogInformation(
                        "LspServerConnectionService: server responded to our own shutdown request.");
                }
            }

            if (shutdownObserved && interceptingPipe is not null && serverProcess is not null)
            {
                // Per the LSP spec, `exit` is only valid after a `shutdown` response was received.
                // Written directly onto the server-bound stream (bypassing the VS-facing pipe) so
                // it goes out before the pipe below is torn down.
                try
                {
                    await interceptingPipe.SendNotificationToServerAsync("exit", null, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "LspServerConnectionService: failed to send exit notification; falling back to Kill().");
                }
            }

            interceptingPipe?.Dispose();
            inspectorLogger?.Dispose();

            if (shutdownObserved && serverProcess is not null && serverProcess.WaitForExit(GracefulExitTimeoutMs))
            {
                _logger.LogInformation(
                    "LspServerConnectionService: server exited gracefully (PID {ProcessId}).", serverProcess.Id);
            }
            else
            {
                if (shutdownObserved)
                    _logger.LogWarning(
                        "LspServerConnectionService: server did not self-terminate within {TimeoutMs}ms of `exit`; killing.",
                        GracefulExitTimeoutMs);

                try { serverProcess?.Kill(); } catch { /* best-effort */ }
            }
        }
        finally
        {
            serverProcess?.Dispose();
            // Disposing the Job Object closes its last handle, which triggers
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE — must happen only after the process has already
            // exited or been killed above, never while a graceful exit is still in flight.
            childJob?.Dispose();
        }
    }
}
