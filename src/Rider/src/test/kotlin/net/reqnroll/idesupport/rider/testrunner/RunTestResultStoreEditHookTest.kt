package net.reqnroll.idesupport.rider.testrunner

import com.intellij.openapi.application.runReadActionBlocking
import com.intellij.openapi.command.WriteCommandAction
import com.intellij.openapi.fileEditor.FileDocumentManager
import com.intellij.testFramework.ApplicationRule
import com.intellij.testFramework.LightVirtualFile
import com.intellij.testFramework.runInEdtAndWait
import net.reqnroll.idesupport.rider.lsp.localPathToLspUri
import org.junit.ClassRule
import org.junit.Test
import kotlin.test.assertEquals
import kotlin.test.assertNotNull
import kotlin.test.assertNull

/**
 * Checks [RunTestResultStore]'s edit hook in a running application: recording a result installs the
 * application-wide document listener (owned by [RunTestResultStore.EditHookOwner]), and an edit to the file then
 * drops that file's results. Needs only [ApplicationRule], since the hook involves no project.
 */
class RunTestResultStoreEditHookTest {
    companion object {
        @JvmField
        @ClassRule
        val applicationRule = ApplicationRule()
    }

    @Test
    fun `editing a file drops the results recorded for it`() {
        val file = LightVirtualFile("EditHook.feature", "Feature: F\n  Scenario: S\n")
        val document = assertNotNull(runReadActionBlocking { FileDocumentManager.getInstance().getDocument(file) })
        val uri = localPathToLspUri(file.path)
        RunTestResultStore.set(uri, 1, RunResult(RunOutcome.PASSED))
        assertEquals(RunOutcome.PASSED, RunTestResultStore.get(uri, 1)?.outcome)

        runInEdtAndWait {
            WriteCommandAction.runWriteCommandAction(null) { document.insertString(0, "# comment\n") }
        }

        assertNull(RunTestResultStore.get(uri, 1))
    }
}
