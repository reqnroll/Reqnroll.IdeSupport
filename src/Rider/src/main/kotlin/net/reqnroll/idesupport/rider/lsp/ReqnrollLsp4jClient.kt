package net.reqnroll.idesupport.rider.lsp

import com.intellij.openapi.components.service
import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.application.ModalityState
import com.intellij.openapi.project.Project
import com.intellij.platform.lsp.api.Lsp4jClient
import com.intellij.platform.lsp.api.LspServerNotificationsHandler
import net.reqnroll.idesupport.rider.lsp.protocol.CopyToClipboardParams
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollEmptyParams
import net.reqnroll.idesupport.rider.telemetry.ReqnrollTelemetryEventInterceptor
import net.reqnroll.idesupport.rider.testrunner.GutterRunOutcomes
import net.reqnroll.idesupport.rider.testrunner.RunTestCodeVisionProvider
import org.eclipse.lsp4j.MessageParams
import org.eclipse.lsp4j.jsonrpc.services.JsonNotification

/**
 * Subclass of the platform's [Lsp4jClient], per that class's own documented extension point ("To
 * handle custom undocumented requests/notifications from the server, plugins need to override
 * [com.intellij.platform.lsp.api.LspClientDescriptor.createLsp4jClient] and return their subclass
 * of this Lsp4jClient... annotated functions... called via reflection by the lsp4j library" —
 * confirmed against the actual platform source, `platform/lsp/src/api/Lsp4jClient.kt` in
 * intellij-community, not assumed): adds the reqnroll-custom server-to-client pushes this plugin
 * needs, `reqnroll/testOutcomes/changed` (LSP-server outcome pipeline), `reqnroll/logMessage`
 * (messages for the Reqnroll tool window), `reqnroll/copyToClipboard` (a picked "Copy step
 * definition(s) to clipboard" quick fix) and `reqnroll/reqnrollProjectDetected` (releases held
 * telemetry).
 *
 * A decorator of [LspServerNotificationsHandler] — the approach [ReqnrollCodeLensRefreshInterceptor]
 * and [ReqnrollInlayHintRefreshInterceptor] use for the *standard* LSP pushes — cannot add this: every
 * [Lsp4jClient] method for the standard set is `final override`, and `reqnroll/testOutcomes/changed`
 * has no standard-set counterpart to decorate in the first place. Only a genuine subclass, with its
 * own `@JsonNotification`-annotated method, gives lsp4j something to dispatch to.
 *
 * Without this, every debounced batch of test results the server pushes (the only signal this
 * plugin gets that an outcome changed outside of its own just-triggered run — see
 * `TestOutcomeTcpListener.cs`'s remarks) logged `Unsupported notification method:
 * reqnroll/testOutcomes/changed` from lsp4j's `GenericEndpoint` and did nothing; confirmed against
 * lsp4j's own source that this is a log-and-drop, not a thrown exception, so it degraded silently
 * to "the Run lens only updates from this plugin's own polling," never actually breaking a run.
 *
 * Standard-set pushes still go through the existing decorator chain, now wrapped one layer deeper by
 * this class's own superclass call — installed via [ReqnrollLspServerDescriptor.createLsp4jClient].
 */
class ReqnrollLsp4jClient(
    private val project: Project,
    handler: LspServerNotificationsHandler,
) : Lsp4jClient(
    ReqnrollTelemetryEventInterceptor(
        project,
        ReqnrollCodeLensRefreshInterceptor(project, ReqnrollInlayHintRefreshInterceptor(project, handler)),
    ),
) {
    @JsonNotification("reqnroll/testOutcomes/changed")
    fun testOutcomesChanged(@Suppress("UNUSED_PARAMETER") params: ReqnrollEmptyParams) {
        ApplicationManager.getApplication().invokeLater(
            { if (!project.isDisposed) RunTestCodeVisionProvider.refreshOpenFeatureEditors(project) },
            ModalityState.any(),
        )
        // Results of runs Rider started itself reach the editor only through this push.
        GutterRunOutcomes.scheduleRefresh(project)
    }

    /**
     * `reqnroll/logMessage`: a message for the user, written to the Reqnroll tool window. Not named
     * `logMessage`, which [Lsp4jClient] already declares (final) for the standard `window/logMessage`.
     */
    @JsonNotification("reqnroll/logMessage")
    fun reqnrollLogMessage(params: MessageParams) = ServerLogMessages.write(params, project)

    /** `reqnroll/copyToClipboard`: text for the IDE clipboard, which LSP itself has no API for. */
    @JsonNotification("reqnroll/copyToClipboard")
    fun copyToClipboard(params: CopyToClipboardParams?) = ServerClipboard.copy(params, project)

    /**
     * `reqnroll/reqnrollProjectDetected` (no params): the solution contains a project that uses
     * Reqnroll, so the telemetry held until then may be sent.
     */
    @JsonNotification("reqnroll/reqnrollProjectDetected")
    fun reqnrollProjectDetected() = project.service<ReqnrollServerEvents>().telemetryGate.open()
}
