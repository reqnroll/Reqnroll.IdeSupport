package net.reqnroll.idesupport.rider.logging

import net.reqnroll.idesupport.rider.telemetry.ClientExceptionTelemetry
import com.intellij.openapi.project.Project
import java.io.File
import java.lang.ref.WeakReference
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.concurrent.CopyOnWriteArrayList

/**
 * One `Info`-or-above [ReqnrollDebugLogger] entry, as handed to a [ReqnrollConsoleSink].
 *
 * An entry may belong to a project: the solution whose work produced it. Several solutions can be
 * open at once, each with its own "Reqnroll" tool window, and the logger is shared by all of them,
 * so the project decides which consoles show the entry (see [isVisibleTo]). The project is held
 * weakly, because the logger keeps recent entries for replay and must not keep a closed project in
 * memory. An entry whose project has since been collected is shown to no project-scoped console.
 */
class ReqnrollConsoleEntry(
    val timestamp: Instant,
    val level: String,
    val message: String,
    val throwable: Throwable?,
    project: Project? = null,
) {
    private val projectRef: WeakReference<Project>? = project?.let(::WeakReference)

    /** True when the entry was logged for a project; false for plugin-wide entries. */
    val hasProject: Boolean get() = projectRef != null

    /**
     * True when a console scoped to [consoleProject] should show this entry: every console shows
     * plugin-wide entries, a console with no project (one that wants everything) shows every entry,
     * and a project's console otherwise shows only that project's entries.
     */
    fun isVisibleTo(consoleProject: Project?): Boolean =
        consoleProject == null || projectRef == null || projectRef.get() === consoleProject
}

/**
 * Receives every [ReqnrollDebugLogger] entry at `Info` level or above — implemented by the
 * "Reqnroll" console tool window's panel (see
 * `net.reqnroll.idesupport.rider.console.ReqnrollConsolePanel`), which registers/unregisters itself via
 * [ReqnrollDebugLogger.addConsoleSink]/[ReqnrollDebugLogger.removeConsoleSink] as it's created and
 * disposed. `Verbose` entries (see [ReqnrollDebugLogger.verbose]) never reach a sink — see that
 * method's doc comment for why the console threshold is fixed rather than configurable.
 *
 * `isReplay` is true for entries logged before the sink registered, which
 * [ReqnrollDebugLogger.addConsoleSink] delivers first from its bounded history; false for live entries.
 * A sink registered for a project receives only the entries [ReqnrollConsoleEntry.isVisibleTo] that project.
 */
fun interface ReqnrollConsoleSink {
    fun accept(entry: ReqnrollConsoleEntry, isReplay: Boolean)
}

/**
 * Client-side glue log, mirroring the VS extension's SynchronousFileLogger convention
 * (src/Core/Reqnroll.IdeSupport.Common/Logging/AsynchronousFileLogger.cs): plugin
 * lifecycle/diagnostic messages — not LSP wire traffic, see CONTRIBUTING.md for why that
 * part isn't replicable here — appended to
 * `<Reqnroll log dir>/reqnroll-rider-ext-<yyyyMMdd>-<pid>.log`, pruned after 10 days. The log
 * directory is a `logs` subfolder of the shared Reqnroll application directory,
 * keeping it separate from unrelated persisted state that directory may hold. Its per-OS
 * resolution follows the VS Code extension's convention (logPaths.ts's resolveLogDirectory),
 * since this plugin runs on the JVM across the same OSes VS Code does, unlike the Windows-only
 * VS extension.
 *
 * Timestamps are UTC — a local time with no offset would mean a log collected from a machine in an unknown timezone couldn't be correlated with
 * the UTC timestamps the LSP server and VS extension write to their own log files.
 *
 * The line shape is the portable subset of the canonical format shared with the
 * .NET side's `LogLineFormatter` — UTC timestamp, a level padded to a fixed width, then the
 * message. The .NET format also carries a managed-thread-id segment; that's specific to the LSP
 * server's multi-threaded handler model (its thread id helps diagnose concurrent-request problems) and has no
 * equivalent here. A per-call "source" segment is likewise not attempted: C# gets that for free
 * from the compiler's `[CallerFilePath]`, which Kotlin has no equivalent of, and this file's ~30
 * call sites already hand-write their originating class name into the message text itself (e.g.
 * `"ReqnrollFeatureInlayHintsController: ..."`) — good enough that a structured field isn't worth
 * a mechanical rewrite of every call site.
 */
object ReqnrollDebugLogger {
    private const val LEVEL_FIELD_WIDTH = 7 // width of "Warning" - the longest level name used here
    private val timestampFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'").withZone(ZoneOffset.UTC)
    private val fileDateFormatter = DateTimeFormatter.ofPattern("yyyyMMdd").withZone(ZoneOffset.UTC)
    private val logFile: File by lazy { resolveLogFile() }
    private val consoleSinks = CopyOnWriteArrayList<SinkRegistration>()

    /** A registered sink and the project whose console it is, or null for a sink that takes every entry. */
    private class SinkRegistration(val sink: ReqnrollConsoleSink, val project: Project?)

    /**
     * How many of the most recent `Info`-or-above entries are kept for replay. The platform creates
     * a tool window's content only when it is first shown, so without this history the console would
     * miss everything logged at startup (server launch, client connection) and usually stay empty.
     */
    internal const val CONSOLE_HISTORY_CAPACITY = 500

    /** Guarded by this object's monitor, like [log] and [addConsoleSink]. */
    private val consoleHistory = ArrayDeque<ReqnrollConsoleEntry>(CONSOLE_HISTORY_CAPACITY)

    /** The effective file-log threshold, sourced from the `REQNROLLVS_DEBUG` environment variable. */
    private val fileLogThreshold: String by lazy { resolveFileLogThreshold(System.getenv("REQNROLLVS_DEBUG")) }

    /**
     * Maps `REQNROLLVS_DEBUG` onto a file-log threshold using the same rules as the LSP server's
     * `SynchronousFileLogger.ApplyDebugEnvironmentOverride`: `1`/`true` mean `Verbose`, otherwise a
     * `Off`/`Error`/`Warning`/`Info`/`Verbose` name (case-insensitive). Unset or unrecognized keeps this
     * log's historical default of writing every level (`Verbose`). Exposed for testing.
     */
    internal fun resolveFileLogThreshold(env: String?): String {
        val value = env?.trim() ?: return "Verbose"
        if (value == "1" || value.equals("true", ignoreCase = true)) return "Verbose"
        return listOf("Off", "Error", "Warning", "Info", "Verbose")
            .firstOrNull { it.equals(value, ignoreCase = true) } ?: "Verbose"
    }

    /** Severity rank: Verbose (1) < Info (2) < Warning (3) < Error (4) < Off (5, above every real level). */
    private fun levelRank(level: String): Int = when (level) {
        "Verbose" -> 1; "Info" -> 2; "Warning" -> 3; "Error" -> 4; else -> 5
    }

    /** True when an entry at [level] should be written under [threshold]; `Off` suppresses every level. Exposed for testing. */
    internal fun shouldLog(level: String, threshold: String): Boolean =
        levelRank(level) >= levelRank(threshold)

    /*
     * The `info`, `warn` and `error` entries reach the "Reqnroll" console. Pass the [Project] the
     * entry belongs to whenever one is at hand, so the entry shows only in that project's console
     * and only that console comes to the front for a warning or error. Leave it null for entries
     * that belong to no single project, such as plugin-wide startup or telemetry; those show in
     * every console.
     */

    fun info(message: String, project: Project? = null) = log("Info", message, null, project)

    fun warn(message: String, throwable: Throwable? = null, project: Project? = null) {
        log("Warning", message, throwable, project)
        reportException(throwable)
    }

    fun error(message: String, throwable: Throwable? = null, project: Project? = null) {
        log("Error", message, throwable, project)
        reportException(throwable)
    }

    /**
     * Every exception this plugin catches and logs at Warning or Error is also reported as client-side
     * exception telemetry (see [ClientExceptionTelemetry] for the privacy contract and rate
     * limits). `Verbose` entries are diagnostics, not failures, and are never reported. Never throws.
     */
    private fun reportException(throwable: Throwable?) {
        if (throwable == null) return
        try {
            ClientExceptionTelemetry.report(throwable)
        } catch (_: Throwable) {
            // Best-effort — telemetry must never break logging or plugin behavior.
        }
    }

    /**
     * The fourth level in the project's shared Error/Warning/Info/Verbose vocabulary (already used
     * by the LSP server's `--log-level` and VS Code's `reqnroll.trace.server`/`traceServerToLogLevel`
     * mapping) — for the per-request diagnostic call sites (folding, inlay hints,
     * per-viewport CodeLens/documentSymbol, project/document sync, telemetry) that fire far too
     * often to belong in the curated console: [log] never forwards `Verbose` entries
     * to a [ReqnrollConsoleSink], only writes them to the file. This is a fixed threshold, not a
     * configurable one — there's no UI surface in this plugin for a user to change it, matching
     * `VsOutputPaneLogger`'s hardcoded default `TraceLevel.Info` on the VS side:
     * `Info`/`Warning`/`Error` always reach the console, `Verbose` never does.
     */
    fun verbose(message: String, throwable: Throwable? = null) = log("Verbose", message, throwable, null)

    /**
     * Registers a sink: it first receives the retained history (up to [CONSOLE_HISTORY_CAPACITY]
     * of the most recent `Info`-or-above entries, oldest first, with `isReplay = true`), then every
     * future entry. Synchronized with [log] so no entry is missed or delivered twice in between.
     *
     * A sink registered for [project] receives, live and in replay, only that project's entries and
     * plugin-wide ones (see [ReqnrollConsoleEntry.isVisibleTo]); with no project it receives every entry.
     */
    @Synchronized
    fun addConsoleSink(sink: ReqnrollConsoleSink, project: Project? = null) {
        for (entry in consoleHistory) {
            if (entry.isVisibleTo(project)) deliver(sink, entry, isReplay = true)
        }
        consoleSinks.add(SinkRegistration(sink, project))
    }

    fun removeConsoleSink(sink: ReqnrollConsoleSink) {
        consoleSinks.removeIf { it.sink === sink }
    }

    /** Renders the UTC timestamp prefix for a log line. Exposed for testing without mocking the system clock. */
    internal fun formatTimestamp(instant: Instant): String = timestampFormatter.format(instant)

    /** Renders one log line's full preamble + message, excluding the trailing newline. Exposed for testing. */
    internal fun formatLine(instant: Instant, level: String, message: String): String =
        "${formatTimestamp(instant)} [${level.padEnd(LEVEL_FIELD_WIDTH)}] $message"

    @Synchronized
    private fun log(level: String, message: String, throwable: Throwable?, project: Project?) {
        if (!shouldLog(level, fileLogThreshold)) return
        val timestamp = Instant.now()
        try {
            logFile.parentFile?.mkdirs()
            val line = buildString {
                append(formatLine(timestamp, level, message))
                if (throwable != null) {
                    append("\n    : ").append(throwable.stackTraceToString().trimEnd().prependIndent("    "))
                }
                append(System.lineSeparator())
            }
            logFile.appendText(line)
        } catch (_: Exception) {
            // Best-effort — a logging failure must never break plugin behavior.
        }

        if (level != "Verbose") {
            val entry = ReqnrollConsoleEntry(timestamp, level, message, throwable, project)
            if (consoleHistory.size == CONSOLE_HISTORY_CAPACITY) consoleHistory.removeFirst()
            consoleHistory.addLast(entry)
            for (registration in consoleSinks) {
                if (entry.isVisibleTo(registration.project)) deliver(registration.sink, entry, isReplay = false)
            }
        }
    }

    private fun deliver(sink: ReqnrollConsoleSink, entry: ReqnrollConsoleEntry, isReplay: Boolean) {
        try {
            sink.accept(entry, isReplay)
        } catch (_: Exception) {
            // A misbehaving/disposed sink must never break logging for the rest.
        }
    }

    /** Empties the replay history so a test starts from a known state. */
    @Synchronized
    internal fun clearConsoleHistoryForTests() {
        consoleHistory.clear()
    }

    private fun resolveLogFile(): File {
        val dir = resolveLogDirectory()
        pruneOldLogs(dir)
        val pid = ProcessHandle.current().pid()
        val date = fileDateFormatter.format(Instant.now())
        return File(dir, "reqnroll-rider-ext-$date-$pid.log")
    }

    private fun resolveLogDirectory(): File =
        logDirectory(System.getProperty("os.name"), System.getenv("LOCALAPPDATA"), System.getProperty("user.home"))

    /**
     * Pure function taking explicit `os.name`/`LOCALAPPDATA`/`user.home` values rather than
     * reading `System.getProperty`/`getenv` directly — lets [resolveLogDirectory]'s per-OS
     * selection be unit tested for every OS without mutating global JVM/environment state. Mirrors
     * [net.reqnroll.idesupport.rider.lsp.ReqnrollServerPathResolver]'s identical rationale for its own
     * `rid`/`isWindows` functions.
     *
     * Returns the `logs` subfolder of the per-OS Reqnroll application directory
     * ([applicationDirectory]), which keeps log files apart from persisted state such as the
     * telemetry installation id.
     */
    internal fun logDirectory(osName: String, localAppData: String?, home: String): File =
        File(applicationDirectory(osName, localAppData, home), "logs")

    /**
     * The per-OS Reqnroll application directory shared with the .NET side's
     * `ReqnrollLogPaths.ResolveApplicationDirectory` and VS Code: `%LOCALAPPDATA%\Reqnroll` on Windows
     * (the local, non-roaming profile), `~/Library/Logs/Reqnroll` on macOS and `~/.local/share/Reqnroll`
     * elsewhere. Pure for the same testability reason as [logDirectory].
     */
    internal fun applicationDirectory(osName: String, localAppData: String?, home: String): File {
        val os = osName.lowercase()
        return when {
            os.contains("win") -> File(localAppData ?: home, "Reqnroll")
            os.contains("mac") -> File(home, "Library/Logs/Reqnroll")
            else -> File(home, ".local/share/Reqnroll")
        }
    }

    private fun pruneOldLogs(dir: File) {
        try {
            val cutoffMillis = System.currentTimeMillis() - 10L * 24 * 60 * 60 * 1000
            dir.listFiles { f -> f.name.startsWith("reqnroll-") && f.name.endsWith(".log") }
                ?.filter { it.lastModified() < cutoffMillis }
                ?.forEach { it.delete() }
        } catch (_: Exception) {
            // Best-effort.
        }
    }
}
