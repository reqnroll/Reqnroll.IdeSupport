package net.reqnroll.idesupport.rider.console

import com.intellij.execution.filters.TextConsoleBuilderFactory
import com.intellij.execution.ui.ConsoleView
import com.intellij.execution.ui.ConsoleViewContentType
import com.intellij.openapi.Disposable
import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.project.Project
import com.intellij.openapi.util.Disposer
import com.intellij.openapi.wm.IdeFocusManager
import com.intellij.openapi.wm.ToolWindow
import net.reqnroll.idesupport.rider.logging.ReqnrollConsoleEntry
import net.reqnroll.idesupport.rider.logging.ReqnrollConsoleSink
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import javax.swing.JComponent

/**
 * The "Reqnroll" tool window's content: a plain [ConsoleView] that
 * [ReqnrollDebugLogger] tees every `Info`-and-above entry into, alongside its existing file write —
 * the Rider equivalent of the VS extension's `VsOutputPaneLogger` (which uses the same
 * `TraceLevel.Info` default threshold) and the VS Code extension's "Reqnroll" output channel.
 *
 * Deliberately not the full [ReqnrollDebugLogger] firehose: per-request diagnostic call sites
 * (folding, inlay hints, per-viewport CodeLens/documentSymbol, project/document sync,
 * telemetry, etc.) log at [ReqnrollDebugLogger.verbose] instead of `info`/`warn`, so they never
 * reach a [ReqnrollConsoleSink] — see that method's doc comment for the "lifecycle + command
 * outcome, not per-request chatter" bar (matching the VS side) driving which call sites
 * use which level.
 *
 * Each open solution has its own panel, registered for its own project, so it shows only that
 * project's entries plus plugin-wide ones (see [ReqnrollDebugLogger.addConsoleSink]).
 */
class ReqnrollConsolePanel(
    private val project: Project,
    private val toolWindow: ToolWindow,
) : Disposable, ReqnrollConsoleSink {
    private val console: ConsoleView = TextConsoleBuilderFactory.getInstance().createBuilder(project).console

    val component: JComponent get() = console.component

    init {
        Disposer.register(this, console)
        ReqnrollDebugLogger.addConsoleSink(this, project)
    }

    override fun dispose() {
        ReqnrollDebugLogger.removeConsoleSink(this)
    }

    /** [ReqnrollDebugLogger] callback — may arrive on any thread, so printing is always dispatched to the EDT. */
    override fun accept(entry: ReqnrollConsoleEntry, isReplay: Boolean) {
        val timestamp = entry.timestamp
        val level = entry.level
        val throwable = entry.throwable
        ApplicationManager.getApplication().invokeLater {
            if (Disposer.isDisposed(toolWindow.disposable)) return@invokeLater

            val contentType = contentTypeForLevel(level)
            console.print("${ReqnrollDebugLogger.formatLine(timestamp, level, entry.message)}\n", contentType)
            if (throwable != null) {
                console.print(
                    throwable.stackTraceToString().trimEnd().prependIndent("    ") + "\n",
                    ConsoleViewContentType.ERROR_OUTPUT,
                )
            }

            if (shouldActivate(level, isReplay, entry.hasProject) { isFocusedWindow() }) {
                toolWindow.activate(null)
            }
        }
    }

    /** True when the IDE frame that last had focus is this panel's project's window. Must run on the EDT. */
    private fun isFocusedWindow(): Boolean =
        IdeFocusManager.getGlobalInstance().lastFocusedFrame?.project === project
}

/**
 * Whether a console entry brings the tool window to the front. Warning-or-worse does, matching
 * VsOutputPaneLogger's ShouldActivate on the VS side and VS Code's autoShowOnWarnOrError; a plain
 * Info entry (e.g. "LSP client connected") is written but doesn't steal focus. Replayed history
 * never does: the window is already being opened or restored, and an old warning shouldn't pull focus.
 *
 * The panel only receives its own project's entries and plugin-wide ones. Its own project's
 * warnings bring it forward. A plugin-wide warning reaches every open solution's panel, so only
 * the one in the focused window comes forward ([isFocusedWindow] is asked only in that case).
 * A top-level function so it is unit-testable without a live `Project`/`ToolWindow`.
 */
internal fun shouldActivate(
    level: String,
    isReplay: Boolean,
    hasProject: Boolean,
    isFocusedWindow: () -> Boolean,
): Boolean {
    if (isReplay || (level != "Warning" && level != "Error")) return false
    return hasProject || isFocusedWindow()
}

/**
 * Maps a [ReqnrollDebugLogger] level string onto the [ConsoleView] content type it renders as.
 * A top-level function (not a [ReqnrollConsolePanel] member) purely so it's unit-testable without
 * constructing the panel itself, which requires a live `Project`/`ToolWindow`.
 */
internal fun contentTypeForLevel(level: String): ConsoleViewContentType = when (level) {
    "Error" -> ConsoleViewContentType.LOG_ERROR_OUTPUT
    "Warning" -> ConsoleViewContentType.LOG_WARNING_OUTPUT
    else -> ConsoleViewContentType.NORMAL_OUTPUT
}
