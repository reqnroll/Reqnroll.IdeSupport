package net.reqnroll.idesupport.rider.actions

import com.intellij.openapi.actionSystem.ActionManager
import com.intellij.openapi.actionSystem.AnAction
import com.intellij.openapi.actionSystem.AnActionEvent
import com.intellij.openapi.actionSystem.CommonDataKeys
import com.intellij.openapi.actionSystem.impl.SimpleDataContext
import com.intellij.testFramework.ApplicationRule
import com.intellij.testFramework.LightVirtualFile
import com.intellij.testFramework.TestActionEvent
import com.intellij.testFramework.runInEdtAndWait
import org.junit.ClassRule
import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertIs
import kotlin.test.assertNotNull
import kotlin.test.assertSame
import kotlin.test.assertTrue

/**
 * Checks [FeatureStepRenameElementAction]: which contexts it claims for Step Rename, that it leaves
 * every other context to the Rename it wraps, and that [FeatureStepRenameElementAction.install]
 * wraps the test application's real `RenameElement` once and uninstall puts it back.
 */
class FeatureStepRenameElementActionTest {
    companion object {
        @JvmField
        @ClassRule
        val applicationRule = ApplicationRule()
    }

    private class RecordingAction : AnAction() {
        var performed = 0
        var updated = 0
        override fun actionPerformed(e: AnActionEvent) { performed++ }
        override fun update(e: AnActionEvent) { updated++ }
    }

    private fun eventIn(fileName: String): AnActionEvent {
        val context = SimpleDataContext.builder()
            .add(CommonDataKeys.VIRTUAL_FILE, LightVirtualFile(fileName))
            .build()
        return TestActionEvent.createTestEvent(context)
    }

    @Test
    fun `a feature editor in a project is Step Rename`() {
        assertTrue(FeatureStepRenameElementAction.appliesTo(hasProject = true, hasEditor = true, extension = "feature"))
    }

    @Test
    fun `the feature extension is matched case-insensitively`() {
        assertTrue(FeatureStepRenameElementAction.appliesTo(hasProject = true, hasEditor = true, extension = "Feature"))
    }

    @Test
    fun `a C# editor keeps the platform Rename`() {
        assertFalse(FeatureStepRenameElementAction.appliesTo(hasProject = true, hasEditor = true, extension = "cs"))
    }

    @Test
    fun `a feature file without an editor keeps the platform Rename`() {
        assertFalse(FeatureStepRenameElementAction.appliesTo(hasProject = true, hasEditor = false, extension = "feature"))
    }

    @Test
    fun `a feature file outside a project keeps the platform Rename`() {
        assertFalse(FeatureStepRenameElementAction.appliesTo(hasProject = false, hasEditor = true, extension = "feature"))
    }

    @Test
    fun `outside a feature editor update and actionPerformed go to the wrapped Rename`() {
        val platformRename = RecordingAction()
        val action = FeatureStepRenameElementAction(platformRename)

        for (name in listOf("Steps.cs", "Login.feature")) {
            val event = eventIn(name)
            action.update(event)
            action.actionPerformed(event)
        }

        assertEquals(2, platformRename.updated)
        assertEquals(2, platformRename.performed)
    }

    @Test
    fun `install wraps the registered Rename once and uninstall restores it`() {
        val manager = ActionManager.getInstance()
        val original = assertNotNull(manager.getAction(FeatureStepRenameElementAction.RENAME_ELEMENT_ACTION_ID))
        try {
            runInEdtAndWait {
                FeatureStepRenameElementAction.install()
                FeatureStepRenameElementAction.install()
            }

            val installed = assertIs<FeatureStepRenameElementAction>(
                manager.getAction(FeatureStepRenameElementAction.RENAME_ELEMENT_ACTION_ID))
            assertSame(original, installed.delegate)

            runInEdtAndWait { FeatureStepRenameElementAction.uninstall() }
            assertSame(original, manager.getAction(FeatureStepRenameElementAction.RENAME_ELEMENT_ACTION_ID))
        } finally {
            runInEdtAndWait { manager.replaceAction(FeatureStepRenameElementAction.RENAME_ELEMENT_ACTION_ID, original) }
        }
    }
}
