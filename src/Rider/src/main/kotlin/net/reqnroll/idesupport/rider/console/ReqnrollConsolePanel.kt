package net.reqnroll.idesupport.rider.console

import com.intellij.execution.filters.TextConsoleBuilderFactory
import com.intellij.execution.ui.ConsoleView
import com.intellij.execution.ui.ConsoleViewContentType
import com.intellij.openapi.Disposable
import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.project.Project
import com.intellij.openapi.util.Disposer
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
 */
class ReqnrollConsolePanel(project: Project, private val toolWindow: ToolWindow) : Disposable, ReqnrollConsoleSink {
    private val console: ConsoleView = TextConsoleBuilderFactory.getInstance().createBuilder(project).console

    val component: JComponent get() = console.component

    init {
        Disposer.register(this, console)
        ReqnrollDebugLogger.addConsoleSink(this)
    }

    override fun dispose() {
        ReqnrollDebugLogger.removeConsoleSink(this)
    }

    /** [ReqnrollDebugLogger] callback — may arrive on any thread, so printing is always dispatched to the EDT. */
    override fun accept(entry: ReqnrollConsoleEntry, isReplay: Boolean) {
        val (timestamp, level, message, throwable) = entry
        ApplicationManager.getApplication().invokeLater {
            if (Disposer.isDisposed(toolWindow.disposable)) return@invokeLater

            val contentType = contentTypeForLevel(level)
            console.print("${ReqnrollDebugLogger.formatLine(timestamp, level, message)}\n", contentType)
            if (throwable != null) {
                console.print(
                    throwable.stackTraceToString().trimEnd().prependIndent("    ") + "\n",
                    ConsoleViewContentType.ERROR_OUTPUT,
                )
            }

            // Warning-or-worse auto-activates the tool window, matching VsOutputPaneLogger's
            // ShouldActivate on the VS side and VS Code's autoShowOnWarnOrError — a plain
            // Info entry (e.g. "LSP client connected") is written but doesn't steal focus.
            // Replayed history never activates: the window is already being opened or restored,
            // and an old warning shouldn't pull focus.
            if (!isReplay && level != "Info") {
                toolWindow.activate(null)
            }
        }
    }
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
