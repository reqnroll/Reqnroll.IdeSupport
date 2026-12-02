package net.reqnroll.idesupport.rider.logging

import com.intellij.openapi.project.Project
import net.reqnroll.idesupport.rider.telemetry.ClientExceptionTelemetry
import java.io.File
import java.lang.reflect.Proxy
import java.time.Instant
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ReqnrollDebugLoggerTest {
    @Test
    fun `formatTimestamp renders UTC with a Z suffix regardless of the JVM default timezone`() {
        // Instant has no timezone of its own; formatTimestamp must render it in UTC even if the
        // JVM's default timezone (java.util.TimeZone.getDefault) is something else entirely —
        // otherwise a log collected from a machine in an unknown timezone couldn't be correlated
        // with the UTC timestamps the LSP server and VS extension write.
        assertEquals(
            "2026-09-06T14:02:11.123Z",
            ReqnrollDebugLogger.formatTimestamp(Instant.parse("2026-09-06T14:02:11.123Z")),
        )
    }

    @Test
    fun `formatLine pads the level to a fixed width and matches the dotnet side's shape`() {
        // Portable subset of Reqnroll.IdeSupport.Common.Logging.LogLineFormatter.FormatPreamble:
        // "<UTC timestamp> [<level padded to 7>] <message>" - no thread id, no
        // source/caller segment (see the class doc comment for why those don't port here).
        assertEquals(
            "2026-09-06T14:02:11.123Z [Info   ] hello",
            ReqnrollDebugLogger.formatLine(Instant.parse("2026-09-06T14:02:11.123Z"), "Info", "hello"),
        )
    }

    @Test
    fun `formatLine pads every real level to the same width`() {
        assertEquals(
            "2026-09-06T14:02:11.123Z [Error  ] x",
            ReqnrollDebugLogger.formatLine(Instant.parse("2026-09-06T14:02:11.123Z"), "Error", "x"),
        )
        assertEquals(
            "2026-09-06T14:02:11.123Z [Warning] x",
            ReqnrollDebugLogger.formatLine(Instant.parse("2026-09-06T14:02:11.123Z"), "Warning", "x"),
        )
        assertEquals(
            "2026-09-06T14:02:11.123Z [Verbose] x",
            ReqnrollDebugLogger.formatLine(Instant.parse("2026-09-06T14:02:11.123Z"), "Verbose", "x"),
        )
    }

    @Test
    fun `logDirectory uses LOCALAPPDATA on Windows`() {
        assertEquals(
            File("C:\\Users\\me\\AppData\\Local", "Reqnroll/logs"),
            ReqnrollDebugLogger.logDirectory("Windows 11", "C:\\Users\\me\\AppData\\Local", "C:\\Users\\me"),
        )
    }

    @Test
    fun `logDirectory falls back to home when LOCALAPPDATA is unset on Windows`() {
        assertEquals(
            File("C:\\Users\\me", "Reqnroll/logs"),
            ReqnrollDebugLogger.logDirectory("Windows 11", null, "C:\\Users\\me"),
        )
    }

    @Test
    fun `logDirectory uses Library-Logs on macOS`() {
        assertEquals(
            File("/Users/me", "Library/Logs/Reqnroll/logs"),
            ReqnrollDebugLogger.logDirectory("Mac OS X", null, "/Users/me"),
        )
    }

    @Test
    fun `logDirectory falls back to XDG-style local-share for anything else`() {
        assertEquals(
            File("/home/me", ".local/share/Reqnroll/logs"),
            ReqnrollDebugLogger.logDirectory("Linux", null, "/home/me"),
        )
    }

    @Test
    fun `logDirectory os detection is case-insensitive`() {
        assertEquals(
            File("C:\\Users\\me", "Reqnroll/logs"),
            ReqnrollDebugLogger.logDirectory("WINDOWS 10", null, "C:\\Users\\me"),
        )
    }

    // Console-sink dispatch — the "Reqnroll" tool window's own mirroring mechanism.
    // These exercise the real info/warn/error entry points (unlike the pure-function tests above)
    // since the sink dispatch happens inside `log()`; the file write itself stays best-effort/
    // exception-swallowed either way, so this doesn't risk failing the test on a read-only CI
    // filesystem.

    /** Records live entries in [entries] and replayed history in [replayed]. */
    private class RecordingSink : ReqnrollConsoleSink {
        val entries = mutableListOf<Triple<String, String, Throwable?>>()
        val replayed = mutableListOf<ReqnrollConsoleEntry>()
        override fun accept(entry: ReqnrollConsoleEntry, isReplay: Boolean) {
            if (isReplay) {
                replayed.add(entry)
            } else {
                entries.add(Triple(entry.level, entry.message, entry.throwable))
            }
        }
    }

    @Test
    fun `addConsoleSink replays earlier Info-and-above entries oldest first, excluding Verbose`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        ReqnrollDebugLogger.info("started")
        ReqnrollDebugLogger.verbose("chatter")
        ReqnrollDebugLogger.warn("careful")

        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        try {
            ReqnrollDebugLogger.info("live")
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(sink)
        }

        assertEquals(listOf("Info" to "started", "Warning" to "careful"), sink.replayed.map { it.level to it.message })
        assertEquals(listOf(Triple<String, String, Throwable?>("Info", "live", null)), sink.entries)
    }

    @Test
    fun `replayed entries keep the timestamp they were logged at`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        val before = Instant.now()
        ReqnrollDebugLogger.info("stamped")
        val after = Instant.now()

        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        ReqnrollDebugLogger.removeConsoleSink(sink)

        val timestamp = sink.replayed.single().timestamp
        assertTrue(!timestamp.isBefore(before) && !timestamp.isAfter(after), "$timestamp not in [$before, $after]")
    }

    @Test
    fun `replay history keeps only the most recent CONSOLE_HISTORY_CAPACITY entries`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        val total = ReqnrollDebugLogger.CONSOLE_HISTORY_CAPACITY + 3
        for (i in 0 until total) {
            ReqnrollDebugLogger.info("entry $i")
        }

        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        ReqnrollDebugLogger.removeConsoleSink(sink)

        assertEquals(ReqnrollDebugLogger.CONSOLE_HISTORY_CAPACITY, sink.replayed.size)
        assertEquals("entry 3", sink.replayed.first().message)
        assertEquals("entry ${total - 1}", sink.replayed.last().message)
    }

    @Test
    fun `a throwing sink during replay does not stop it from being registered`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        ReqnrollDebugLogger.info("old")
        val live = mutableListOf<String>()
        val sink = ReqnrollConsoleSink { entry, isReplay ->
            if (isReplay) throw IllegalStateException("replay failure")
            live.add(entry.message)
        }

        ReqnrollDebugLogger.addConsoleSink(sink)
        try {
            ReqnrollDebugLogger.info("new")
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(sink)
        }

        assertEquals(listOf("new"), live)
    }

    @Test
    fun `info, warn, and error all reach every registered console sink`() {
        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        try {
            ReqnrollDebugLogger.info("hello")
            ReqnrollDebugLogger.warn("careful")
            ReqnrollDebugLogger.error("broken")
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(sink)
        }

        assertEquals(
            listOf(
                Triple<String, String, Throwable?>("Info", "hello", null),
                Triple<String, String, Throwable?>("Warning", "careful", null),
                Triple<String, String, Throwable?>("Error", "broken", null),
            ),
            sink.entries,
        )
    }

    @Test
    fun `verbose (the per-request-chatter level) never reaches a registered console sink`() {
        // The threshold this asserts is fixed, not configurable — see verbose()'s doc comment
        // for why (matching VsOutputPaneLogger's hardcoded TraceLevel.Info on the VS
        // side): Verbose is where folding/inlay-hints/per-viewport-CodeLens/etc. log,
        // and none of that belongs in the curated console.
        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        try {
            ReqnrollDebugLogger.verbose("chatter")
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(sink)
        }

        assertEquals(emptyList(), sink.entries)
    }

    @Test
    fun `removeConsoleSink stops further dispatch to that sink`() {
        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        ReqnrollDebugLogger.removeConsoleSink(sink)

        ReqnrollDebugLogger.error("too late")

        assertEquals(emptyList(), sink.entries)
    }

    // Per-project console filtering: every open solution has its own console, and each shows only
    // its own project's entries plus plugin-wide ones (those logged with no project).

    /** A stand-in [Project]; the logger only compares projects by identity, so no method is ever called. */
    private fun fakeProject(name: String): Project =
        Proxy.newProxyInstance(Project::class.java.classLoader, arrayOf(Project::class.java)) { proxy, method, args ->
            when (method.name) {
                "equals" -> proxy === args?.get(0)
                "hashCode" -> System.identityHashCode(proxy)
                "toString" -> "FakeProject($name)"
                else -> throw UnsupportedOperationException(method.name)
            }
        } as Project

    @Test
    fun `a project's sink receives its own and plugin-wide live entries but not another project's`() {
        val alpha = fakeProject("alpha")
        val beta = fakeProject("beta")
        val alphaSink = RecordingSink()
        val betaSink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(alphaSink, alpha)
        ReqnrollDebugLogger.addConsoleSink(betaSink, beta)
        try {
            ReqnrollDebugLogger.info("alpha started", project = alpha)
            ReqnrollDebugLogger.warn("beta careful", project = beta)
            ReqnrollDebugLogger.error("alpha broken", project = alpha)
            ReqnrollDebugLogger.info("plugin-wide")
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(alphaSink)
            ReqnrollDebugLogger.removeConsoleSink(betaSink)
        }

        assertEquals(listOf("alpha started", "alpha broken", "plugin-wide"), alphaSink.entries.map { it.second })
        assertEquals(listOf("beta careful", "plugin-wide"), betaSink.entries.map { it.second })
    }

    @Test
    fun `a project's sink replays only its own and plugin-wide history`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        val alpha = fakeProject("alpha")
        val beta = fakeProject("beta")
        ReqnrollDebugLogger.info("plugin started")
        ReqnrollDebugLogger.info("alpha server started", project = alpha)
        ReqnrollDebugLogger.warn("beta server crashed", project = beta)
        ReqnrollDebugLogger.info("alpha connected", project = alpha)

        val alphaSink = RecordingSink()
        val betaSink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(alphaSink, alpha)
        ReqnrollDebugLogger.addConsoleSink(betaSink, beta)
        ReqnrollDebugLogger.removeConsoleSink(alphaSink)
        ReqnrollDebugLogger.removeConsoleSink(betaSink)

        assertEquals(
            listOf("plugin started", "alpha server started", "alpha connected"),
            alphaSink.replayed.map { it.message },
        )
        assertEquals(listOf("plugin started", "beta server crashed"), betaSink.replayed.map { it.message })
    }

    @Test
    fun `a sink registered without a project receives every project's entries`() {
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        val alpha = fakeProject("alpha")
        ReqnrollDebugLogger.info("alpha old", project = alpha)

        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink)
        try {
            ReqnrollDebugLogger.info("alpha new", project = alpha)
        } finally {
            ReqnrollDebugLogger.removeConsoleSink(sink)
        }

        assertEquals(listOf("alpha old"), sink.replayed.map { it.message })
        assertEquals(listOf("alpha new"), sink.entries.map { it.second })
    }

    @Test
    fun `entries record whether they belong to a project`() {
        val alpha = fakeProject("alpha")
        ReqnrollDebugLogger.clearConsoleHistoryForTests()
        ReqnrollDebugLogger.warn("mine", project = alpha)
        ReqnrollDebugLogger.warn("plugin-wide")

        val sink = RecordingSink()
        ReqnrollDebugLogger.addConsoleSink(sink, alpha)
        ReqnrollDebugLogger.removeConsoleSink(sink)

        assertEquals(listOf("mine" to true, "plugin-wide" to false), sink.replayed.map { it.message to it.hasProject })
    }

    @Test
    fun `isVisibleTo shows plugin-wide entries everywhere and project entries only to that project`() {
        val alpha = fakeProject("alpha")
        val beta = fakeProject("beta")
        val now = Instant.now()
        val pluginWide = ReqnrollConsoleEntry(now, "Info", "x", null)
        val alphaEntry = ReqnrollConsoleEntry(now, "Info", "x", null, alpha)

        assertTrue(pluginWide.isVisibleTo(alpha))
        assertTrue(pluginWide.isVisibleTo(null))
        assertTrue(alphaEntry.isVisibleTo(alpha))
        assertTrue(alphaEntry.isVisibleTo(null))
        assertFalse(alphaEntry.isVisibleTo(beta))
    }

    @Test
    fun `resolveFileLogThreshold defaults to Verbose when unset or unrecognized`() {
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold(null))
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold(""))
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold("not-a-level"))
    }

    @Test
    fun `resolveFileLogThreshold treats 1 and true as Verbose`() {
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold("1"))
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold("TRUE"))
    }

    @Test
    fun `resolveFileLogThreshold accepts level names case-insensitively`() {
        assertEquals("Off", ReqnrollDebugLogger.resolveFileLogThreshold("off"))
        assertEquals("Error", ReqnrollDebugLogger.resolveFileLogThreshold("ERROR"))
        assertEquals("Warning", ReqnrollDebugLogger.resolveFileLogThreshold("Warning"))
        assertEquals("Info", ReqnrollDebugLogger.resolveFileLogThreshold("info"))
        assertEquals("Verbose", ReqnrollDebugLogger.resolveFileLogThreshold("verbose"))
    }

    @Test
    fun `shouldLog filters by threshold`() {
        assertTrue(ReqnrollDebugLogger.shouldLog("Verbose", "Verbose"))
        assertFalse(ReqnrollDebugLogger.shouldLog("Verbose", "Info"))
        assertTrue(ReqnrollDebugLogger.shouldLog("Info", "Info"))
        assertFalse(ReqnrollDebugLogger.shouldLog("Info", "Warning"))
        assertTrue(ReqnrollDebugLogger.shouldLog("Error", "Warning"))
        assertFalse(ReqnrollDebugLogger.shouldLog("Warning", "Error"))
    }

    @Test
    fun `shouldLog with an Off threshold suppresses every level`() {
        for (level in listOf("Verbose", "Info", "Warning", "Error")) {
            assertFalse(ReqnrollDebugLogger.shouldLog(level, "Off"), level)
        }
    }

    private fun <T> withRecordedExceptionTelemetry(block: (MutableList<Map<String, String>>) -> T): T {
        val sent = mutableListOf<Map<String, String>>()
        val previous = ClientExceptionTelemetry.replaceSessionForTests(
            ClientExceptionTelemetry.Reporter { _, props -> sent.add(props) },
        )
        try {
            return block(sent)
        } finally {
            ClientExceptionTelemetry.replaceSessionForTests(previous)
        }
    }

    @Test
    fun `warn and error with a throwable report it as client exception telemetry`() {
        withRecordedExceptionTelemetry { sent ->
            ReqnrollDebugLogger.warn("ReqnrollDebugLoggerTest: warn hook", java.io.IOException("warn-hook"))
            ReqnrollDebugLogger.error("ReqnrollDebugLoggerTest: error hook", IllegalStateException("error-hook"))

            assertEquals(listOf("warn-hook", "error-hook"), sent.map { it["Message"] })
        }
    }

    @Test
    fun `entries without a throwable and verbose entries are not reported`() {
        withRecordedExceptionTelemetry { sent ->
            ReqnrollDebugLogger.warn("ReqnrollDebugLoggerTest: no throwable")
            ReqnrollDebugLogger.info("ReqnrollDebugLoggerTest: info")
            ReqnrollDebugLogger.verbose("ReqnrollDebugLoggerTest: verbose", java.io.IOException("verbose-only"))

            assertEquals(0, sent.size)
        }
    }
}
