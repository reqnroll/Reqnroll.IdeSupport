package net.reqnroll.idesupport.rider.console

import com.intellij.execution.ui.ConsoleViewContentType
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ReqnrollConsolePanelTest {
    @Test
    fun `contentTypeForLevel maps Error to the LOG_ERROR content type`() {
        assertEquals(ConsoleViewContentType.LOG_ERROR_OUTPUT, contentTypeForLevel("Error"))
    }

    @Test
    fun `contentTypeForLevel maps Warning to the LOG_WARNING content type`() {
        assertEquals(ConsoleViewContentType.LOG_WARNING_OUTPUT, contentTypeForLevel("Warning"))
    }

    @Test
    fun `contentTypeForLevel maps Info (and anything else) to plain NORMAL_OUTPUT`() {
        assertEquals(ConsoleViewContentType.NORMAL_OUTPUT, contentTypeForLevel("Info"))
        assertEquals(ConsoleViewContentType.NORMAL_OUTPUT, contentTypeForLevel("Verbose"))
    }

    @Test
    fun `shouldActivate brings the window forward for its own project's warnings and errors without asking about focus`() {
        val neverAsked = { error("focus should not be consulted for a project entry") }
        assertTrue(shouldActivate("Warning", isReplay = false, hasProject = true, isFocusedWindow = neverAsked))
        assertTrue(shouldActivate("Error", isReplay = false, hasProject = true, isFocusedWindow = neverAsked))
    }

    @Test
    fun `shouldActivate brings the window forward for a plugin-wide warning only in the focused window`() {
        assertTrue(shouldActivate("Warning", isReplay = false, hasProject = false) { true })
        assertFalse(shouldActivate("Warning", isReplay = false, hasProject = false) { false })
        assertFalse(shouldActivate("Error", isReplay = false, hasProject = false) { false })
    }

    @Test
    fun `shouldActivate never activates for Info or replayed entries`() {
        assertFalse(shouldActivate("Info", isReplay = false, hasProject = true) { true })
        assertFalse(shouldActivate("Warning", isReplay = true, hasProject = true) { true })
        assertFalse(shouldActivate("Error", isReplay = true, hasProject = false) { true })
    }
}
