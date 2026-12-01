package net.reqnroll.idesupport.rider.telemetry

import net.reqnroll.idesupport.rider.lsp.ReqnrollServerEvents
import com.intellij.openapi.project.Project
import com.intellij.openapi.components.service
import net.reqnroll.idesupport.rider.ReqnrollPlugin
import com.intellij.ide.util.PropertiesComponent
import com.intellij.openapi.application.ApplicationInfo
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import java.net.URI
import java.net.http.HttpClient
import java.net.http.HttpRequest
import java.net.http.HttpResponse
import java.time.Duration
import java.time.Instant
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit

/**
 * Transmits `telemetry/event` notifications forwarded by [ReqnrollTelemetryEventInterceptor] to
 * Application Insights, giving Rider parity with VS
 * ([TelemetryEventInterceptor][net.reqnroll.idesupport.rider.telemetry] equivalent:
 * `Reqnroll.IdeSupport.VisualStudio.Extension.LspInterception.TelemetryEventInterceptor` +
 * `TelemetryTransmitter.cs`) and VS Code (`src/VSCode/src/telemetry.ts`), which both already
 * forward every server-emitted event to this same Application Insights resource — Rider was the
 * one client with no consumer for `telemetry/event` at all.
 *
 * Posts directly to the public Application Insights ingestion REST endpoint via the JDK's built-in
 * `java.net.http.HttpClient` rather than pulling in the (Java, not Kotlin/Gradle-friendly)
 * Application Insights SDK — the wire format is small and stable
 * (https://learn.microsoft.com/azure/azure-monitor/app/api-custom-events-metrics), so a dependency
 * wasn't justified for one event type.
 */
object RiderTelemetryTransmitter {
    // Same Application Insights resource VS's TelemetryTransmitter.cs and VS Code's telemetry.ts
    // use (see TelemetryConnections.kt), so usage events from every Reqnroll IDE client land in the
    // same place. Which resource (dev or prod) is fixed at build time, except that the
    // `runIde` dev sandbox (`reqnroll.devSandbox`, see build.gradle.kts) is always dev.
    private val ENVIRONMENT = effectiveEnvironment(TelemetryBuildConfig.ENVIRONMENT, System.getProperty("reqnroll.devSandbox") == "true")
    private val INSTRUMENTATION_KEY = TelemetryConnections.instrumentationKey(ENVIRONMENT)
    private val INGESTION_ENDPOINT = TelemetryConnections.ingestionEndpoint(ENVIRONMENT)

    /** A dev sandbox is always `dev`, so a `prod` build setting never sends a developer's `runIde` session to prod. */
    internal fun effectiveEnvironment(buildEnvironment: String, isDevSandbox: Boolean): String =
        if (isDevSandbox) "dev" else buildEnvironment

    /** Developer override, shared with VS and VS Code: an Application Insights connection string. */
    internal const val CONNECTION_STRING_ENV_VAR = "REQNROLL_DEBUG_TELEMETRY_CONNECTION_STRING"

    internal data class Connection(val instrumentationKey: String, val endpoint: String)

    private val BUILT_IN_CONNECTION = Connection(INSTRUMENTATION_KEY, INGESTION_ENDPOINT)

    /**
     * Pure/parameterized like [isEnabled]. Uses [envValue] when it carries a non-empty
     * `InstrumentationKey` (and, optionally, an `IngestionEndpoint`, to which `/v2/track` is
     * appended); anything else falls back to the built-in connection and is reported to [onInvalid].
     */
    internal fun resolveConnection(envValue: String?, onInvalid: (String) -> Unit = {}): Connection =
        parseOverride(envValue, onInvalid) ?: BUILT_IN_CONNECTION

    private fun parseOverride(envValue: String?, onInvalid: (String) -> Unit = {}): Connection? {
        val value = envValue?.trim()
        if (value.isNullOrEmpty()) return null
        val parts = value.split(';').mapNotNull { part ->
            val idx = part.indexOf('=')
            if (idx > 0) part.substring(0, idx).trim().lowercase() to part.substring(idx + 1).trim() else null
        }.toMap()
        val key = parts["instrumentationkey"]
        if (key.isNullOrEmpty()) {
            onInvalid("$CONNECTION_STRING_ENV_VAR has no InstrumentationKey; ignoring it.")
            return null
        }
        val endpoint = parts["ingestionendpoint"]?.takeIf { it.isNotEmpty() }
            ?.let { it.trimEnd('/') + "/v2/track" } ?: INGESTION_ENDPOINT
        return Connection(key, endpoint)
    }

    private val connection: Connection by lazy {
        resolveConnection(System.getenv(CONNECTION_STRING_ENV_VAR)) { ReqnrollDebugLogger.info(it) }
    }

    // Same env-var opt-out contract as Reqnroll.IdeSupport.Common.Telemetry.EnableTelemetryChecker
    // (used by VS's transmitter) — kept identical rather than inventing a Rider-specific setting,
    // since REQNROLL_TELEMETRY_ENABLED is meant to be a single cross-IDE kill switch.
    internal const val TELEMETRY_ENV_VAR = "REQNROLL_TELEMETRY_ENABLED"

    /**
     * Client-originated telemetry event names — mirrors `TelemetryEvents.cs` in the shared
     * `Reqnroll.IdeSupport.Common` project (`src/Core/Reqnroll.IdeSupport.Common/Telemetry/TelemetryEvents.cs`)
     * and the VS Code copy in `src/VSCode/src/telemetryEvents.ts`. Server-originated events
     * (forwarded by [ReqnrollTelemetryEventInterceptor]) need no entries here. Keep the three
     * copies in sync.
     */
    internal const val COMMAND_GO_TO_HOOK = "Command.GoToHook"

    /** A genuine Go To Definition (F12 / Ctrl+click) on a step. Property `LocationCount`: navigable bindings offered, 0 when there was nowhere to go. */
    internal const val COMMAND_GO_TO_STEP_DEFINITION = "Command.GoToStepDefinition"

    /** Server-originated lookup event; read by [net.reqnroll.idesupport.rider.navigation.GoToStepDefinitionTelemetry]. */
    internal const val LOOKUP_FIND_STEP_DEFINITIONS = "Lookup.FindStepDefinitions"

    /** A clickable tag's link was followed. No properties: the URL and tag text are never sent. */
    internal const val COMMAND_TAG_LINK = "Command.TagLink"

    // Server-lifecycle events: sent by the client because a dead server cannot report
    // itself. `Reason` is always one of the SERVER_FAILURE_REASON_* values below, `AttemptNumber` the
    // 1-based start attempt in this IDE session. Mirror of ServerLifecycleTelemetry.cs.
    internal const val SERVER_PROCESS_START_FAILED = "Server.Process.StartFailed"
    internal const val SERVER_PROCESS_EXITED_UNEXPECTEDLY = "Server.Process.ExitedUnexpectedly"
    internal const val SERVER_PROCESS_CONNECTION_LOST = "Server.Process.ConnectionLost"
    internal const val SERVER_PROCESS_RESTARTED = "Server.Process.Restarted"

    internal const val SERVER_FAILURE_REASON_START_FAILED = "StartFailed"
    internal const val SERVER_FAILURE_REASON_PROCESS_EXITED = "ProcessExited"
    internal const val SERVER_FAILURE_REASON_CONNECTION_LOST = "ConnectionLost"
    internal const val SERVER_FAILURE_REASON_SESSION_ENDED = "SessionEnded"

    /** Exception caught in the plugin's own code; same event the server sends for its exceptions. See [ClientExceptionTelemetry]. */
    internal const val ERROR_UNHANDLED_EXCEPTION = "Error.UnhandledException"

    /**
     * `Source` property of [COMMAND_GO_TO_HOOK]: how the navigation was
     * started. Closed set shared with VS and VS Code (`GoToHookSources.cs` / `GoToHookSource` in
     * `telemetryEvents.ts`); keep the copies in sync. Event-scoped key: the LSP server's
     * `TelemetryProperties.Source` uses the same literal for a class name on `UnhandledException`.
     */
    internal const val GO_TO_HOOK_SOURCE_PROPERTY = "Source"
    internal const val GO_TO_HOOK_SOURCE_COMMAND = "Command"
    internal const val GO_TO_HOOK_SOURCE_CONTEXT_MENU = "ContextMenu"
    internal const val GO_TO_HOOK_SOURCE_CODE_LENS = "CodeLens"

    // Extension lifecycle events, parity with VS's WelcomeService. Mirror of the same
    // constants in TelemetryEvents.cs.
    internal const val LIFECYCLE_EXTENSION_LOADED = "Lifecycle.Extension.Loaded"
    internal const val LIFECYCLE_EXTENSION_INSTALLED = "Lifecycle.Extension.Installed"
    internal const val LIFECYCLE_EXTENSION_UPGRADED = "Lifecycle.Extension.Upgraded"
    internal const val LIFECYCLE_USAGE_RECORDED = "Lifecycle.Usage.Recorded"
    internal const val OLD_EXTENSION_VERSION_PROPERTY = "OldExtensionVersion"
    internal const val USAGE_DAYS_PROPERTY = "UsageDays"

    internal const val IDE_CLIENT = "rider"

    private const val INSTALLATION_ID_PROPERTY_KEY = "net.reqnroll.idesupport.telemetry.installationId"

    // Bounded timeouts: without them a black-holed endpoint leaves one pending request and
    // socket per event until the OS gives up.
    internal val CONNECT_TIMEOUT: Duration = Duration.ofSeconds(5)
    internal val REQUEST_TIMEOUT: Duration = Duration.ofSeconds(5)

    private val httpClient: HttpClient by lazy { newHttpClient() }

    internal fun newHttpClient(): HttpClient = HttpClient.newBuilder().connectTimeout(CONNECT_TIMEOUT).build()

    internal val breaker = TelemetryCircuitBreaker(
        onFirstFailure = { ReqnrollDebugLogger.info(it) },
        onSuppressedFailure = { ReqnrollDebugLogger.verbose("RiderTelemetryTransmitter: $it") },
    )

    /**
     * Transmits [eventName]/[properties] to Application Insights unless telemetry is disabled;
     * always mirrors the attempt (sent or not) to the local debug log, matching VS's
     * `TelemetryTransmitter.TransmitEvent` and VS Code's `telemetry.ts#sendTelemetryEvent`.
     */
    fun transmit(eventName: String, properties: Map<String, Any?>) =
        transmitNow(eventName, properties, Instant.now())

    /**
     * Transmits an event that belongs to [project]'s solution: held by that project's
     * [ReqnrollProjectTelemetryGate] until its language server reports a Reqnroll project (errors,
     * server start failures, install and upgrade excepted). A held event keeps the time it was raised.
     * Use this for anything a solution without Reqnroll must not send; the plain [transmit] above is
     * only for events that are never held or that are sent after a gate has opened.
     */
    fun transmit(project: Project, eventName: String, properties: Map<String, Any?>) {
        // A closing solution's services are gone; its project-scoped events go with it.
        if (project.isDisposed) return
        transmit(project.service<ReqnrollServerEvents>().telemetryGate, eventName, properties)
    }

    /** [transmit] through [gate] directly, for the owner of the gate (no service lookup). */
    fun transmit(gate: ReqnrollProjectTelemetryGate, eventName: String, properties: Map<String, Any?>) {
        val timestamp = Instant.now()
        gate.send(eventName) { transmitNow(eventName, properties, timestamp) }
    }

    private fun transmitNow(eventName: String, properties: Map<String, Any?>, timestamp: Instant) {
        val debugLog = RiderTelemetryDebugLog.fromEnvironment()
        val enabled = isEnabled(System.getenv(TELEMETRY_ENV_VAR))
        val stringProps = stampedProperties(properties)

        if (!enabled) {
            ReqnrollDebugLogger.verbose("RiderTelemetryTransmitter: telemetry disabled; dropping $eventName")
            debugLog.record("host", eventName, stringProps, enabled = false, transmitted = false)
            return
        }

        if (breaker.isOpen) {
            debugLog.record("host", eventName, stringProps, enabled = true, transmitted = false, error = "telemetry endpoint unreachable")
            return
        }

        try {
            val body = buildEnvelope(eventName, installationId(), stringProps, timestamp, connection.instrumentationKey)
            post(httpClient, URI.create(connection.endpoint), body, breaker) { reason ->
                debugLog.record("host", eventName, stringProps, enabled = true, transmitted = false, error = reason)
            }

            debugLog.record("host", eventName, stringProps, enabled = true, transmitted = true)
        } catch (ex: Exception) {
            // A telemetry failure must never break the plugin — same posture as VS's
            // TelemetryTransmitter.TransmitEvent catch-all.
            ReqnrollDebugLogger.verbose("RiderTelemetryTransmitter: error preparing $eventName", ex)
            breaker.recordFailure(ex.message ?: ex.javaClass.simpleName)
            debugLog.record("host", eventName, stringProps, enabled = true, transmitted = false, error = ex.message)
        }
    }

    /**
     * The properties as transmitted: stringified with the host identity stamped. The debug-log
     * mirror records this too, so it shows `IdeClient`/`ClientSessionId` like the envelope does. A failure to read
     * the IDE or plugin version falls back to the unstamped properties rather than failing the caller.
     */
    private fun stampedProperties(properties: Map<String, Any?>): Map<String, String> {
        val stringProps = LinkedHashMap<String, String>()
        properties.forEach { (key, value) -> if (value != null) stringProps[key] = value.toString() }
        try {
            stampClientIdentity(stringProps, ideVersion(), extensionVersion())
        } catch (_: Exception) {
            // Identity is best-effort; telemetry must never break the plugin.
        }
        return stringProps
    }

    /**
     * Retry policy for transient delivery failures: up to [maxAttempts] sends in total, waiting
     * `baseDelay * 2^(attempt-1)` between them (or the server's `Retry-After`), never longer than [maxDelay].
     */
    internal data class RetryPolicy(val maxAttempts: Int, val baseDelay: Duration, val maxDelay: Duration)

    internal val RETRY_POLICY = RetryPolicy(maxAttempts = 3, baseDelay = Duration.ofSeconds(1), maxDelay = Duration.ofSeconds(30))

    /** Statuses Microsoft's Application Insights SDKs retry: 408, 429 and 5xx. Others (400, 401, 402, 403, 404, 413...) are final. */
    internal fun isRetryableStatus(status: Int): Boolean = status == 408 || status == 429 || status in 500..599

    /** Wait before send number `attempt + 1`: the server's `Retry-After` seconds if valid, else exponential backoff; capped by [RetryPolicy.maxDelay]. */
    internal fun retryDelay(attempt: Int, policy: RetryPolicy, retryAfter: String? = null): Duration {
        val requested = retryAfter?.trim()?.toLongOrNull()?.takeIf { it >= 0 }?.let { Duration.ofSeconds(it) }
            ?: policy.baseDelay.multipliedBy(1L shl (attempt - 1).coerceIn(0, 20))
        return if (requested > policy.maxDelay) policy.maxDelay else requested
    }

    /**
     * Fire-and-forget POST of [body]; never throws. Transport failures (DNS, refused/reset, an HTTP/2
     * `GOAWAY`, TLS, timeout) and retryable statuses (see [isRetryableStatus]) are retried per
     * [retryPolicy]; once those are exhausted -- or for any non-retryable failure such as a proxy's
     * 403/407 -- [breaker] opens and [onFailure] is told, so an unreachable endpoint costs at most
     * the first in-flight requests. No retry is scheduled once the breaker is open.
     */
    internal fun post(
        client: HttpClient,
        endpoint: URI,
        body: String,
        breaker: TelemetryCircuitBreaker,
        timeout: Duration = REQUEST_TIMEOUT,
        retryPolicy: RetryPolicy = RETRY_POLICY,
        onFailure: (String) -> Unit = {},
    ) {
        try {
            val request = HttpRequest.newBuilder()
                .uri(endpoint)
                .timeout(timeout)
                .header("Content-Type", "application/json")
                .POST(HttpRequest.BodyPublishers.ofString(body))
                .build()

            send(client, request, breaker, retryPolicy, 1, onFailure)
        } catch (ex: Exception) {
            // Synchronous failure (e.g. unresolvable host surfaced eagerly) -- same policy.
            giveUp(ex.message ?: ex.javaClass.simpleName, breaker, onFailure)
        }
    }

    private fun giveUp(reason: String, breaker: TelemetryCircuitBreaker, onFailure: (String) -> Unit) {
        breaker.recordFailure(reason)
        onFailure(reason)
    }

    private fun send(
        client: HttpClient,
        request: HttpRequest,
        breaker: TelemetryCircuitBreaker,
        policy: RetryPolicy,
        attempt: Int,
        onFailure: (String) -> Unit,
    ) {
        client.sendAsync(request, HttpResponse.BodyHandlers.discarding())
            .whenComplete { response, ex ->
                val reason = when {
                    ex != null -> (ex.cause ?: ex).let { it.message ?: it.javaClass.simpleName }
                    response.statusCode() !in 200..299 -> "HTTP ${response.statusCode()}"
                    else -> return@whenComplete
                }
                val retryable = ex != null || isRetryableStatus(response.statusCode())
                if (!retryable || attempt >= policy.maxAttempts || breaker.isOpen) {
                    giveUp(reason, breaker, onFailure)
                    return@whenComplete
                }

                val delay = retryDelay(attempt, policy, response?.headers()?.firstValue("Retry-After")?.orElse(null))
                ReqnrollDebugLogger.verbose("RiderTelemetryTransmitter: attempt $attempt failed ($reason); retrying in ${delay.toMillis()} ms")
                CompletableFuture.delayedExecutor(delay.toMillis(), TimeUnit.MILLISECONDS).execute {
                    try {
                        send(client, request, breaker, policy, attempt + 1, onFailure)
                    } catch (e: Exception) {
                        giveUp(e.message ?: e.javaClass.simpleName, breaker, onFailure)
                    }
                }
            }
    }

    /**
     * Stamps the host's client identity on every event. `IdeClient` is the canonical
     * cross-IDE key, also stamped by the LSP server on server-originated events with the same
     * `visualstudio`/`vscode`/`rider` vocabulary; it is only added when absent so a server-stamped
     * value is never overridden, and covers host-originated events (GoToHook) the server never sees.
     */
    internal fun stampClientIdentity(
        properties: MutableMap<String, String>,
        ideVersion: String,
        extensionVersion: String,
    ) {
        properties.putIfAbsent("IdeClient", IDE_CLIENT)
        properties["Ide"] = "JetBrains Rider"
        properties["IdeVersion"] = ideVersion
        properties["ExtensionVersion"] = extensionVersion
        properties.putIfAbsent(ClientSession.PROPERTY_NAME, ClientSession.id) // identifies this IDE process
    }

    /**
     * The anonymous installation id sent as `ai.user.id`: a random GUID created on the first event that
     * telemetry permits and kept in the application-level [PropertiesComponent]. That component is stored
     * in the IDE's `other.xml`, which the platform never roams or syncs, so the id stays with this
     * installation. Only called after the opt-out check in [transmit], so nothing is created while
     * telemetry is off.
     */
    private fun installationId(): String {
        val store = PropertiesComponent.getInstance()
        return store.getValue(INSTALLATION_ID_PROPERTY_KEY) ?: UUID.randomUUID().toString().also {
            store.setValue(INSTALLATION_ID_PROPERTY_KEY, it)
        }
    }

    private fun ideVersion(): String = ApplicationInfo.getInstance().fullVersion

    private fun extensionVersion(): String = ReqnrollPlugin.descriptor()?.version ?: "unknown"

    /**
     * Pure/parameterized so the opt-out check is testable without mutating real environment state
     * — mirrors [net.reqnroll.idesupport.rider.lsp.ReqnrollServerPathResolver]'s rid/isWindows rationale.
     */
    internal fun isEnabled(envValue: String?): Boolean = envValue == null || envValue == "1"

    /**
     * Pure/parameterized Application Insights `TrackEvent` envelope builder — see
     * https://learn.microsoft.com/azure/azure-monitor/app/api-custom-events-metrics#event-telemetry.
     * `properties` values are pre-stringified by the caller (Application Insights properties are
     * always strings), matching VS's `TelemetryTransmitter.TransmitEvent`.
     */
    internal fun buildEnvelope(
        eventName: String,
        installationId: String,
        properties: Map<String, String>,
        timestamp: Instant,
        instrumentationKey: String = INSTRUMENTATION_KEY,
    ): String {
        val propsJson = properties.entries.joinToString(",") { (key, value) -> "${jsonString(key)}:${jsonString(value)}" }
        return """
            {"name":"Microsoft.ApplicationInsights.Event","time":"$timestamp","iKey":${jsonString(instrumentationKey)},"tags":{"ai.user.id":${jsonString(installationId)}},"data":{"baseType":"EventData","baseData":{"ver":2,"name":${jsonString(eventName)},"properties":{$propsJson}}}}
        """.trimIndent()
    }

    private fun jsonString(value: String): String {
        val escaped = buildString {
            for (c in value) {
                when (c) {
                    '\\' -> append("\\\\")
                    '"' -> append("\\\"")
                    '\n' -> append("\\n")
                    '\r' -> append("\\r")
                    '\t' -> append("\\t")
                    else -> if (c.code < 0x20) append("\\u%04x".format(c.code)) else append(c)
                }
            }
        }
        return "\"$escaped\""
    }
}
