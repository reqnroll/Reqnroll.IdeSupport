package net.reqnroll.idesupport.rider.actions

import com.intellij.openapi.actionSystem.ActionUpdateThread
import com.intellij.openapi.actionSystem.AnAction
import com.intellij.openapi.actionSystem.AnActionEvent
import com.intellij.openapi.actionSystem.CommonDataKeys
import net.reqnroll.idesupport.rider.lsp.localPathToLspUri

/**
 * Rename Step, `.feature`-file side: the *Reqnroll: Rename Step...* context-menu entry for the
 * `reqnroll/renameTargets` disambiguation + standard `textDocument/rename` flow. It has no shortcut
 * of its own: the platform's Rename (`RenameElement`, Shift+F6 and every other keymap's Rename
 * shortcut) runs the same flow in `.feature` editors through [FeatureStepRenameElementAction].
 * The actual request/disambiguation/apply logic lives in [RenameStepRunner].
 */
class RenameFeatureStepAction : AnAction() {
    override fun getActionUpdateThread(): ActionUpdateThread = ActionUpdateThread.BGT

    override fun update(e: AnActionEvent) {
        val file = e.getData(CommonDataKeys.VIRTUAL_FILE)
        e.presentation.isEnabledAndVisible = FeatureStepRenameElementAction.appliesTo(
            hasProject = e.project != null,
            hasEditor = e.getData(CommonDataKeys.EDITOR) != null,
            extension = file?.extension)
    }

    override fun actionPerformed(e: AnActionEvent) {
        val project = e.project ?: return
        val editor = e.getData(CommonDataKeys.EDITOR) ?: return
        val file = e.getData(CommonDataKeys.VIRTUAL_FILE) ?: return

        val uri = localPathToLspUri(file.path)
        val position = lspCaretPosition(editor)

        RenameStepRunner.run(project, uri, position.line, position.character)
    }
}
