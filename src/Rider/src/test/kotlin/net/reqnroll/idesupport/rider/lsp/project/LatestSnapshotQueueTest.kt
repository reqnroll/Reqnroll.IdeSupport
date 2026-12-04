package net.reqnroll.idesupport.rider.lsp.project

import kotlin.test.Test
import kotlin.test.assertEquals

class LatestSnapshotQueueTest {
    /** Collects queued work so each test decides when it runs. */
    private val pending = ArrayDeque<Runnable>()
    private val queue = LatestSnapshotQueue { pending.addLast(it) }

    private fun runPending() {
        while (pending.isNotEmpty()) pending.removeFirst().run()
    }

    @Test
    fun `work for the latest ticket runs`() {
        val ran = mutableListOf<String>()
        val ticket = queue.newTicket()

        queue.runIfLatest(ticket) { ran += "a" }
        runPending()

        assertEquals(listOf("a"), ran)
    }

    @Test
    fun `work for a ticket replaced before it starts is skipped`() {
        val ran = mutableListOf<String>()
        val first = queue.newTicket()
        val second = queue.newTicket()

        queue.runIfLatest(first) { ran += "first" }
        queue.runIfLatest(second) { ran += "second" }
        runPending()

        assertEquals(listOf("second"), ran)
    }

    @Test
    fun `an older ticket queued after the latest one is skipped`() {
        val ran = mutableListOf<String>()
        val first = queue.newTicket()
        val second = queue.newTicket()

        queue.runIfLatest(second) { ran += "second" }
        queue.runIfLatest(first) { ran += "first" }
        runPending()

        assertEquals(listOf("second"), ran)
    }

    @Test
    fun `work that started before a newer ticket still runs, and the newer work runs after it`() {
        val ran = mutableListOf<String>()
        val first = queue.newTicket()

        queue.runIfLatest(first) {
            ran += "first"
            val second = queue.newTicket()
            queue.runIfLatest(second) { ran += "second" }
        }
        runPending()

        assertEquals(listOf("first", "second"), ran)
    }
}
