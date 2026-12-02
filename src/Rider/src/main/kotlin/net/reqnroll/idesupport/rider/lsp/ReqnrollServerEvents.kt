package net.reqnroll.idesupport.rider.lsp

import net.reqnroll.idesupport.rider.telemetry.ReqnrollProjectTelemetryGate
import com.intellij.execution.process.ProcessHandler
import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.components.Service
import com.intellij.openapi.progress.ProcessCanceledException
import com.intellij.openapi.project.Project
import com.intellij.platform.lsp.api.LspServerListener
import com.intellij.platform.lsp.api.LspServerManager
import com.intellij.platform.lsp.api.LspServerState
import com.intellij.util.concurrency.AppExecutorUtil
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.telemetry.RiderTelemetryTransmitter
import org.eclipse.lsp4j.InitializeResult
import java.util.concurrent.TimeUnit

/**
 * The Reqnroll server's lifecycle for one project, as seen through the platform's public
 * [LspServerListener] (handed out by [ReqnrollLspServerDescriptor.lspServerListener]) plus the
 * descriptor's launch hook. Feeds two consumers: [ReqnrollLspServerReadiness] (run something once
 * the server has completed its LSP handshake) and the server-lifecycle telemetry
 * ([ReqnrollServerLifecycleTelemetry]).
 *
 * The platform sets [LspServerState.Running] before it calls [serverInitialized], so a subscriber
 * is never notified before the server is ready to receive notifications. The platform calls the
 * listener on the thread that reads the server's messages and does not finish the handshake until
 * the call returns, so [serverInitialized] only hands the subscribers to a pooled thread (one
 * dispatch per transition, subscribers in registration order) rather than running them itself.
 * Subscribers therefore run shortly *after* the handshake completes, never on the EDT.
 */
@Service(Service.Level.PROJECT)
class ReqnrollServerEvents(private val project: Project) : LspServerListener {
    private val runningSubscribers = RunningSubscribers(
        dispatch = { work -> ApplicationManager.getApplication().executeOnPooledThread(work) },
        isCancelled = { project.isDisposed },
        log = ReqnrollDebugLogger::verbose,
        logFailure = ReqnrollDebugLogger::error,
    )
    private val processTracker = ReqnrollServerProcessTracker()

    /** This solution's telemetry gate: reset on every server start, opened by `reqnroll/reqnrollProjectDetected`. */
    val telemetryGate = ReqnrollProjectTelemetryGate()
    private val restartPolicy = ServerRestartPolicy()
    private val telemetry = ReqnrollServerLifecycleTelemetry(
        { eventName, properties -> RiderTelemetryTransmitter.transmit(telemetryGate, eventName, properties) },
        processTracker::startDetails,
        // Waits for the process to finish terminating, so never on the thread that reported the stop.
        { onReady ->
            // Bound now, while the run that stopped is still the current one.
            val describeExit = processTracker.exitDescriber()
            ApplicationManager.getApplication().executeOnPooledThread {
                try {
                    onReady(describeExit(ReqnrollServerProcessTracker.EXIT_DETAILS_TIMEOUT_MS))
                } catch (e: Exception) {
                    ReqnrollDebugLogger.error("ReqnrollServerEvents: reporting the server exit failed", e, project = project)
                }
            }
        },
    )

    /** The `--server-session-id` for the server being launched; set by [serverStarting]. */
    val serverSessionId: String?
        get() = processTracker.sessionId

    /**
     * Whether the platform currently has the Reqnroll server in [LspServerState.Running]. Read from the
     * platform on every call: a restart replaces the server (via `fileOpened`) before the new process
     * is launched, and the old server's stop is not reported before then, so any state tracked from
     * the listener callbacks alone is stale exactly when a restart's readiness check runs.
     */
    val isRunning: Boolean
        get() = LspServerManager.getInstance(project)
            .getServersForProvider(ReqnrollLspServerSupportProvider::class.java)
            .firstOrNull()?.state == LspServerState.Running

    /** The server process is about to be launched (first start, or any restart): gives it a fresh session id. */
    fun serverStarting() {
        // Telemetry is held per server session: this process must report a Reqnroll project itself.
        telemetryGate.reset()
        processTracker.onStarting()
        telemetry.onStateChanged(LspServerState.Initializing)
    }

    /** The server process was created; its stderr and exit feed the exit telemetry. */
    fun serverProcessStarted(handler: ProcessHandler) {
        processTracker.onProcessStarted(handler)
    }

    /** Launching the server process threw, so the platform will not report a stop. */
    fun serverStartFailed() {
        telemetry.onStateChanged(LspServerState.ShutdownUnexpectedly)
    }

    override fun serverInitialized(params: InitializeResult) {
        // Must not throw: the platform finishes the handshake only after this callback returns, so an
        // escaping exception would leave it waiting for the connect timeout.
        try {
            telemetry.onStateChanged(LspServerState.Running)
        } catch (e: ProcessCanceledException) {
            throw e
        } catch (e: Exception) {
            ReqnrollDebugLogger.error("ReqnrollServerEvents: reporting the server start failed", e, project = project)
        }
        // Returns at once, for the same reason.
        runningSubscribers.notifyRunning()
    }

    override fun serverStopped(shutdownNormally: Boolean) {
        telemetry.onStateChanged(
            if (shutdownNormally) LspServerState.ShutdownNormally else LspServerState.ShutdownUnexpectedly,
        )
        if (!shutdownNormally) scheduleRestart()
    }

    /**
     * The platform leaves a crashed server registered in [LspServerState.ShutdownUnexpectedly], so it
     * never starts a replacement on its own. Restarts are capped by [restartPolicy]; past the cap the
     * server stays stopped until the user restarts it.
     */
    private fun scheduleRestart() {
        if (!restartPolicy.tryAcquire()) {
            ReqnrollDebugLogger.warn("ReqnrollServerEvents: server crashed again too soon; not restarting automatically", project = project)
            return
        }
        AppExecutorUtil.getAppScheduledExecutorService().schedule({
            try {
                if (!project.isDisposed) {
                    LspServerManager.getInstance(project).stopAndRestartIfNeeded(ReqnrollLspServerSupportProvider::class.java)
                }
            } catch (e: Exception) {
                ReqnrollDebugLogger.error("ReqnrollServerEvents: automatic server restart failed", e, project = project)
            }
        }, RESTART_DELAY_MS, TimeUnit.MILLISECONDS)
    }

    /** Calls [onRunning] after every transition to running until the returned handle is invoked. */
    fun subscribeRunning(onRunning: () -> Unit): () -> Unit = runningSubscribers.subscribe(onRunning)

    private companion object {
        const val RESTART_DELAY_MS = 1000L
    }
}
