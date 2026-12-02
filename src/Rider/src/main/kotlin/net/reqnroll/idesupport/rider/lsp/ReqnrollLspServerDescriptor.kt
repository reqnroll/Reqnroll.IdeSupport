package net.reqnroll.idesupport.rider.lsp

import com.intellij.execution.configurations.GeneralCommandLine
import com.intellij.execution.process.OSProcessHandler
import com.intellij.openapi.components.service
import com.intellij.openapi.project.Project
import com.intellij.openapi.vfs.VirtualFile
import com.intellij.platform.lsp.api.Lsp4jClient
import com.intellij.platform.lsp.api.LspServerListener
import com.intellij.platform.lsp.api.LspServerNotificationsHandler
import com.intellij.platform.lsp.api.ProjectWideLspServerDescriptor
import com.intellij.platform.lsp.api.customization.LspCommandsSupport
import com.intellij.platform.lsp.api.customization.LspDiagnosticsSupport
import com.intellij.platform.lsp.api.customization.LspSemanticTokensSupport
import net.reqnroll.idesupport.rider.isCsExtension
import net.reqnroll.idesupport.rider.isFeatureExtension
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.diagnostics.ReqnrollLspDiagnosticsSupport
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollLanguageServer
import net.reqnroll.idesupport.rider.lsp.semantictokens.ReqnrollSemanticTokensSupport
import org.eclipse.lsp4j.ClientCapabilities
import org.eclipse.lsp4j.CodeLensWorkspaceCapabilities
import org.eclipse.lsp4j.FormattingCapabilities
import org.eclipse.lsp4j.InlayHintWorkspaceCapabilities
import org.eclipse.lsp4j.OnTypeFormattingCapabilities
import org.eclipse.lsp4j.RangeFormattingCapabilities
import org.eclipse.lsp4j.TextDocumentClientCapabilities
import org.eclipse.lsp4j.WorkspaceClientCapabilities
import org.eclipse.lsp4j.services.LanguageServer
import net.reqnroll.idesupport.rider.telemetry.ClientSession

/**
 * Central configuration point for the Reqnroll LSP server as far as Rider's generic
 * `com.intellij.platform.lsp.api` client is concerned: which files it covers, how to launch it,
 * and which optional client-side customizations (go to definition, semantic token coloring, the
 * custom reqnroll-prefixed protocol extensions) to enable. One instance is created per project by
 * [ReqnrollLspServerSupportProvider].
 */
class ReqnrollLspServerDescriptor(project: Project) :
    ProjectWideLspServerDescriptor(project, "Reqnroll") {

    // Unlike semantic tokens/completion/diagnostics (which default to auto-enable based
    // on server capability), the platform defaults Go To Definition support to off —
    // must opt in explicitly. DefinitionHandler implements it server-side via the standard
    // textDocument/definition request (no Rider-specific navigation code needed). Hover isn't
    // implemented server-side, so left disabled.
    override val lspGoToDefinitionSupport: Boolean = true

    // Without this, Rider's platform default only colors the LSP *standard* token type
    // vocabulary (confirmed by decompiling LspSemanticTokensSupport.getTextAttributesKey — a
    // fixed switch over ~23 hardcoded names) and silently ignores our custom `reqnroll.*`
    // names — same class of problem VS's built-in colorizer has. See
    // com/reqnroll/ide/rider/lsp/semantictokens/ReqnrollSemanticTokensSupport.kt.
    override val lspSemanticTokensSupport: LspSemanticTokensSupport = ReqnrollSemanticTokensSupport()

    // Diagnostic messages (e.g. the ambiguous-step "Ambiguous steps:\n<candidate1>\n<candidate2>..."
    // text built by MatchResult.CreateMultiMatch) are plain LSP strings — no markdown/HTML per spec.
    // Confirmed by decompiling LspDiagnosticsSupport.getTooltip: the platform default forwards
    // Diagnostic.message verbatim into AnnotationBuilder.tooltip(String), which Rider's hover popup
    // renders as HTML, collapsing bare '\n' the same as any other whitespace run — so multi-candidate
    // messages rendered with the platform default all merge onto one row instead of one candidate per
    // line. See com/reqnroll/ide/rider/lsp/diagnostics/ReqnrollLspDiagnosticsSupport.kt.
    override val lspDiagnosticsSupport: LspDiagnosticsSupport = ReqnrollLspDiagnosticsSupport()

    // Deliberately NO lspFormattingSupport: its presence enables the platform's LspFormattingService,
    // whose formatting task uses sendRequestSync and so swallows the server's -32803 "edit rejected"
    // error. Whole-document Reformat Code is handled by ReqnrollFormattingService instead.
    // The dynamic-registration capabilities advertised in clientCapabilities below stay: they are
    // harmless without the platform service, and the server registers its handlers dynamically.


    // Rider 2026.2 renders textDocument/codeLens natively and runs a clicked lens's command through
    // this; without it the server's client-side commands (reqnroll.findStepUsages, ...) go back to the
    // server as workspace/executeCommand and nothing happens.
    override val lspCommandsSupport: LspCommandsSupport = ReqnrollLspCommandsSupport()

    // Adds the reqnroll-prefixed client-to-server notifications (ReqnrollNotificationSender) on top
    // of the standard LanguageServer interface. Confirmed against Rider 2024.3.5's actual
    // bundled LspServerDescriptor.class that this property genuinely exists and is overridable
    // at this platform version — see docs/Rider-Project-Document-Sync-Implementation-Plan.md.
    // Kotlin `open val` in the superclass — must override as `val`, not `fun getXxx()`, even
    // though the compiled superclass's JVM member is a getLsp4jServerClass() method.
    override val lsp4jServerClass: Class<out LanguageServer> = ReqnrollLanguageServer::class.java

    /** This server covers `.feature` files (Gherkin) and `.cs` files (step-definition bindings). */
    override fun isSupportedFile(file: VirtualFile): Boolean =
        isFeatureExtension(file.extension) || isCsExtension(file.extension)

    /**
     * Returns a [ReqnrollLsp4jClient], which layers in, in order: `workspace/inlayHint/refresh`
     * also refreshing `.feature` inlay hints (see [ReqnrollInlayHintRefreshInterceptor]),
     * `workspace/codeLens/refresh` also refreshing the step-usages CodeVision lens (see
     * [ReqnrollCodeLensRefreshInterceptor]), `telemetry/event` forwarded to Application Insights
     * (see [net.reqnroll.idesupport.rider.telemetry.ReqnrollTelemetryEventInterceptor]), and — the one
     * reqnroll-custom push, which needs a real [Lsp4jClient] subclass rather than another
     * decorator, see that class's doc comment — `reqnroll/testOutcomes/changed` refreshing the
     * Run lens.
     */
    override fun createLsp4jClient(handler: LspServerNotificationsHandler): Lsp4jClient =
        ReqnrollLsp4jClient(project, handler)

    // Rider's own default ClientCapabilities doesn't advertise workspace.inlayHint.refreshSupport
    // (confirmed live: the server's InlayHintRefreshHandler never fired — its capability guard
    // saw it as unset — while the equivalent semanticTokens.refreshSupport, which Rider *does*
    // advertise, fired every time). Presumably because Rider's generic client has no built-in
    // consumer for inlay hints to refresh (same "capability-name bookkeeping only" finding noted
    // elsewhere in this file). Since ReqnrollInlayHintRefreshInterceptor gives it a real one now,
    // advertise the capability truthfully rather than leaving the server's push silently gated off.
    // Rider's generic LspFormattingService (no longer enabled, see the note on lspFormattingSupport above) only treated a server as
    // "explicitly wanting" to format a file when it finds a *dynamically registered*
    // textDocument/formatting capability whose DocumentSelector matches that file — confirmed by
    // decompiling LspServerImpl's private capability-lookup helper, which reads solely from
    // LspDynamicCapabilities and never consults the static documentFormattingProvider flag from the
    // initialize response (that flag only feeds the separate, already-satisfied
    // hasFormattingRelatedCapabilities check). GherkinFormattingHandler is registered server-side via
    // AddHandler<>() (dynamic registration, per lsp-handler-dynamic-registration precedent), but
    // OmniSharp only attempts it when the client advertises dynamicRegistration=true for the
    // capability — Rider's platform default doesn't. Same gap class as workspace.inlayHint.refreshSupport
    // above; fixed the same way, for all three formatting-related capabilities the server implements
    // (document, range, on-type — see GherkinFormattingHandler).
    override val clientCapabilities: ClientCapabilities
        get() = super.clientCapabilities.apply {
            val workspaceCapabilities = workspace ?: WorkspaceClientCapabilities().also { workspace = it }
            workspaceCapabilities.inlayHint = InlayHintWorkspaceCapabilities(true)
            // Not required for the server to actually send workspace/codeLens/refresh (it does so
            // unconditionally, unlike the capability-gated inlayHint/semanticTokens refreshes —
            // see BindingRegistryChangedHandler.RequestCodeLensRefreshAsync), but advertised
            // truthfully now that ReqnrollCodeLensRefreshInterceptor gives it a real consumer.
            workspaceCapabilities.codeLens = CodeLensWorkspaceCapabilities(true)

            val textDocumentCapabilities = textDocument ?: TextDocumentClientCapabilities().also { textDocument = it }
            textDocumentCapabilities.formatting = FormattingCapabilities(true)
            textDocumentCapabilities.rangeFormatting = RangeFormattingCapabilities(true)
            textDocumentCapabilities.onTypeFormatting = OnTypeFormattingCapabilities(true)
        }

    // Resolved while the project is alive: the platform asks for the listener again when it stops the
    // server during project close, by which point looking the service up throws AlreadyDisposedException.
    private val events = project.service<ReqnrollServerEvents>()

    /** Reports the server's handshake completion and stop to [ReqnrollServerEvents]. */
    override val lspServerListener: LspServerListener
        get() = events

    /**
     * Launches the server process, reporting the attempt to [ReqnrollServerEvents]. A launch that
     * throws (server binary missing, process cannot be spawned) never reaches the platform's
     * [LspServerListener.serverStopped], so the failure is reported here.
     */
    override fun startServerProcess(): OSProcessHandler {
        events.serverStarting()
        try {
            return super.startServerProcess().also(events::serverProcessStarted)
        } catch (ex: Exception) {
            events.serverStartFailed()
            throw ex
        }
    }

    /** Resolves the bundled server executable and builds the launch command line, with the log level chosen per [resolveLogLevel]. */
    override fun createCommandLine(): GeneralCommandLine {
        val serverPath = try {
            ReqnrollServerPathResolver.resolve()
        } catch (ex: Exception) {
            ReqnrollDebugLogger.error("createCommandLine: failed to resolve LSP server path", ex, project = project)
            throw ex
        }

        // "reqnroll.devSandbox" is set by build.gradle.kts only on the JVM that `runIde` launches
        // (a local dev sandbox) — never present in a real installed plugin — so local dev gets
        // full diagnostic logging without needing a manual override every time.
        val logLevel = resolveLogLevel(System.getProperty("reqnroll.devSandbox") == "true")

        // Set by events.serverStarting() just before the platform builds this command line, once per start.
        val sessionArguments = events.serverSessionId
            ?.let { listOf(ReqnrollServerProcessTracker.SERVER_SESSION_ID_ARGUMENT, it) }
            .orEmpty()

        ReqnrollDebugLogger.info(
            "createCommandLine: launching $serverPath --ide rider --log-level $logLevel " +
                "${ClientSession.SERVER_ARGUMENT_NAME} ${ClientSession.id} ${sessionArguments.joinToString(" ")}", project = project)
        return GeneralCommandLine(serverPath.toString())
            .withParameters("--ide", "rider", "--log-level", logLevel, ClientSession.SERVER_ARGUMENT_NAME, ClientSession.id)
            .withParameters(sessionArguments)
    }

    companion object {
        /** Pure/parameterized so it's testable without mutating the real System property — see ReqnrollServerPathResolver's identical rationale. */
        internal fun resolveLogLevel(isDevSandbox: Boolean): String =
            if (isDevSandbox) "Verbose" else "Warning"
    }
}
