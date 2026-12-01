namespace Reqnroll.IdeSupport.VisualStudio.Extension.LspInterception;

/// <summary>
/// Decides how long a language server relaunch waits when the previous server ended in a way that
/// suggests Windows or Visual Studio is tearing down: the process was terminated from outside
/// (exit code <c>0x40010004</c>, <c>DBG_TERMINATE_PROCESS</c>), or Windows announced that the user
/// session is ending (log off, restart or shut down).
/// </summary>
/// <remarks>
/// <para>
/// A process started while the session is ending fails to initialise its DLLs and exits at once
/// with <c>0xC0000142</c> (<c>STATUS_DLL_INIT_FAILED</c>), which telemetry showed for relaunches
/// made within a second of the previous server being terminated. Waiting gives the teardown time to
/// reach Visual Studio itself: its shutdown disposes <see cref="LspServerConnectionService"/>, and
/// a disposed service abandons the relaunch instead of starting a process.
/// </para>
/// <para>
/// The wait is bounded rather than a refusal: a session end can be cancelled (a user cancels the
/// log off when an application asks to save), and a server terminated from outside for another
/// reason should still come back. Once the hold has passed and the service is still alive, the
/// relaunch goes ahead as before.
/// </para>
/// </remarks>
internal sealed class ServerRelaunchHold
{
    /// <summary>
    /// <c>DBG_TERMINATE_PROCESS</c>: the exit code of a process terminated from outside, which is
    /// what Windows uses for the server when the session ends or its console host goes away.
    /// </summary>
    internal const int HostTerminatedExitCode = 0x40010004;

    /// <summary>How long after a host-terminated exit a relaunch waits, by default.</summary>
    internal static readonly TimeSpan DefaultHostTerminatedSettle = TimeSpan.FromSeconds(3);

    /// <summary>How long after Windows announces the session is ending a relaunch waits, by default.</summary>
    internal static readonly TimeSpan DefaultSessionEndingHold = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _hostTerminatedSettle;
    private readonly TimeSpan _sessionEndingHold;

    // UTC ticks of the last session-ending announcement; 0 when there has been none.
    private long _sessionEndingUtcTicks;

    public ServerRelaunchHold()
        : this(DefaultHostTerminatedSettle, DefaultSessionEndingHold)
    {
    }

    internal ServerRelaunchHold(TimeSpan hostTerminatedSettle, TimeSpan sessionEndingHold)
    {
        _hostTerminatedSettle = hostTerminatedSettle;
        _sessionEndingHold    = sessionEndingHold;
    }

    /// <summary>Records that Windows announced the user session is ending.</summary>
    public void OnSessionEnding(DateTime utcNow) =>
        Interlocked.Exchange(ref _sessionEndingUtcTicks, utcNow.ToUniversalTime().Ticks);

    /// <summary>
    /// The time until which a relaunch should wait, or <see langword="null"/> to launch now.
    /// </summary>
    /// <param name="previousExitCode">The previous server's exit code, when it had exited.</param>
    /// <param name="previousExitUtc">When the previous server exited, when known.</param>
    /// <param name="utcNow">The current time.</param>
    public DateTime? HoldUntil(int? previousExitCode, DateTime? previousExitUtc, DateTime utcNow)
    {
        DateTime? until = null;

        if (previousExitCode == HostTerminatedExitCode)
            until = (previousExitUtc ?? utcNow) + _hostTerminatedSettle;

        var sessionEndingTicks = Interlocked.Read(ref _sessionEndingUtcTicks);
        if (sessionEndingTicks != 0)
        {
            var sessionEndingUntil = new DateTime(sessionEndingTicks, DateTimeKind.Utc) + _sessionEndingHold;
            if (until is null || sessionEndingUntil > until)
                until = sessionEndingUntil;
        }

        return until > utcNow ? until : null;
    }
}
