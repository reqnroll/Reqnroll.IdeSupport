#nullable enable

using System;
using System.Collections.Generic;

namespace Reqnroll.IdeSupport.Common.Telemetry;

/// <summary>
/// Holds a host's telemetry until the current language-server session reports that the workspace
/// contains a project that uses Reqnroll (<c>reqnroll/reqnrollProjectDetected</c>), so an IDE that
/// loads the extension for a solution without Reqnroll sends nothing but errors, server start
/// failures, and install or upgrade events.
/// </summary>
/// <remarks>
/// <para>
/// Every event the host transmits passes through <see cref="Send"/>, the ones the server relays
/// included: the server sends the notification before anything it would report about the Reqnroll
/// project, so the gate is open by the time those arrive. Errors, server start failures, install and
/// upgrade are never held (see <see cref="IsAlwaysAllowed"/>); the normal consent and opt-out checks
/// still apply to them.
/// </para>
/// <para>
/// The gate belongs to a server session, not to the IDE process: the host calls <see cref="Reset"/>
/// whenever it starts a new server process, which closes the gate again until that server reports a
/// Reqnroll project. So after a Reqnroll solution is closed and one without Reqnroll is opened, the
/// second solution's telemetry is held like the first's was. The server reports again on every start.
/// </para>
/// <para>
/// Held events are sent in order when the gate opens. At most <see cref="MaxHeldEvents"/> are kept;
/// later ones are dropped, and so is everything still held when the session ends (a reset) or the IDE
/// closes without a Reqnroll project having been seen.
/// </para>
/// </remarks>
public sealed class ReqnrollProjectTelemetryGate
{
    /// <summary>The upper bound on events held while the gate is closed.</summary>
    public const int MaxHeldEvents = 200;

    private readonly object _lock = new();
    private readonly List<Action> _openedListeners = new();

    // Null while the gate is open; otherwise the events held until it opens.
    private List<Action>? _held = new();

    /// <summary>The instance shared by everything in one IDE process.</summary>
    public static ReqnrollProjectTelemetryGate Shared { get; } = new();

    /// <summary><see langword="true"/> while the current server session has reported a Reqnroll project.</summary>
    public bool IsOpen
    {
        get { lock (_lock) return _held is null; }
    }

    /// <summary>
    /// Runs <paramref name="listener"/> once, when the gate next opens (after the held events are
    /// sent), or right away on the calling thread if it is already open. A listener registered while
    /// the gate is closed keeps waiting through a <see cref="Reset"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Open"/> runs the listener on whichever thread delivered the server's notification,
    /// so a listener that needs another thread, or does real work, should only start that work.
    /// </remarks>
    public void OnOpened(Action listener)
    {
        if (listener is null)
            throw new ArgumentNullException(nameof(listener));

        lock (_lock)
        {
            if (_held is not null)
            {
                _openedListeners.Add(listener);
                return;
            }
        }

        RunSafely(listener);
    }

    /// <summary>
    /// <see langword="true"/> for events sent even before a Reqnroll project is seen: errors
    /// (<c>Error.*</c>), the extension being installed or upgraded, and the server failing to start
    /// or exiting unexpectedly.
    /// </summary>
    public static bool IsAlwaysAllowed(string? eventName) =>
        (eventName is not null && eventName.StartsWith("Error.", StringComparison.Ordinal)) ||
        eventName == TelemetryEvents.LifecycleExtensionInstalled ||
        eventName == TelemetryEvents.LifecycleExtensionUpgraded ||
        eventName == TelemetryEvents.ServerProcessStartFailed ||
        eventName == TelemetryEvents.ServerProcessExitedUnexpectedly ||
        eventName == TelemetryEvents.ServerProcessConnectionLost;

    /// <summary>
    /// Runs <paramref name="send"/> now if the gate is open or the event is always allowed,
    /// otherwise holds it until <see cref="Open"/>.
    /// </summary>
    public void Send(string? eventName, Action send)
    {
        if (!IsAlwaysAllowed(eventName))
        {
            lock (_lock)
            {
                if (_held is not null)
                {
                    if (_held.Count < MaxHeldEvents)
                        _held.Add(send);
                    return;
                }
            }
        }

        send();
    }

    /// <summary>
    /// Opens the gate, sends the held events in order, then runs the <see cref="OnOpened"/> listeners.
    /// Does nothing while already open.
    /// </summary>
    public void Open()
    {
        List<Action>? held;
        Action[] listeners;
        lock (_lock)
        {
            held = _held;
            if (held is null)
                return;
            _held = null;
            listeners = _openedListeners.ToArray();
            _openedListeners.Clear();
        }

        foreach (var send in held)
            RunSafely(send);
        foreach (var listener in listeners)
            RunSafely(listener);
    }

    /// <summary>
    /// Closes the gate for a new server session: later events are held until that server reports a
    /// Reqnroll project. Events still held from the previous session are dropped, since that session
    /// never reported one. <see cref="OnOpened"/> listeners still waiting keep waiting for the next open.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_held is null)
                _held = new List<Action>();
            else
                _held.Clear();
        }
    }

    private static void RunSafely(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // Telemetry must never surface to the user, and one failure must not stop the rest.
        }
    }
}
