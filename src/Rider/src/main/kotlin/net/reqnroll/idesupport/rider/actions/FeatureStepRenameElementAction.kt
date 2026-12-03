package net.reqnroll.idesupport.rider.actions

import com.intellij.ide.plugins.DynamicPluginListener
import com.intellij.ide.plugins.IdeaPluginDescriptor
import com.intellij.openapi.actionSystem.ActionManager
import com.intellij.openapi.actionSystem.AnAction
import com.intellij.openapi.actionSystem.AnActionEvent
import com.intellij.openapi.actionSystem.AnActionWrapper
import com.intellij.openapi.actionSystem.CommonDataKeys
import com.intellij.openapi.application.EDT
import com.intellij.openapi.project.Project
import com.intellij.openapi.startup.ProjectActivity
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import net.reqnroll.idesupport.rider.isFeatureExtension
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.localPathToLspUri

/**
 * Rename, as registered under the platform's `RenameElement` action ID. In a `.feature` editor it
 * runs the Reqnroll Step Rename ([RenameStepRunner]), the same flow as *Reqnroll: Rename Step...*;
 * everywhere else it is the action it wraps (Rider's own Rename), unchanged.
 *
 * Without it, the standard Rename in a `.feature` file never reaches the Step Rename flow. It
 * offers a rename box that looks like ours, but the request it ends in carries no picked binding,
 * so the server answers "No step definition found at this position" and nothing is renamed.
 * Step Rename needs `reqnroll/renameTargets` and `reqnroll/selectRenameTarget` before
 * `textDocument/rename`, and the `WorkspaceEdit` applied here, which only [RenameStepRunner] does.
 *
 * It takes over the `RenameElement` registration itself ([install]) rather than competing for its
 * shortcuts, so the Refactor menu, the editor context menu, Refactor This and every keymap's Rename
 * shortcut (Shift+F6, Ctrl+R,R, F2, ...) all reach it. Like Step Into, it wraps whatever is
 * registered under that ID once start-up is over, since Rider may register its own Rename there.
 */
class FeatureStepRenameElementAction(platformRename: AnAction) : AnActionWrapper(platformRename) {
    override fun update(e: AnActionEvent) {
        if (appliesTo(e)) {
            e.presentation.isEnabledAndVisible = true
            return
        }
        super.update(e)
    }

    override fun actionPerformed(e: AnActionEvent) {
        val project = e.project
        val editor = e.getData(CommonDataKeys.EDITOR)
        val file = e.getData(CommonDataKeys.VIRTUAL_FILE)
        if (project == null || editor == null || file == null || !isFeatureExtension(file.extension)) {
            super.actionPerformed(e)
            return
        }

        val position = lspCaretPosition(editor)
        ReqnrollDebugLogger.info(
            "FeatureStepRenameElementAction: running Step Rename for ${file.path} at ${position.line}:${position.character}",
            project = project)
        RenameStepRunner.run(project, localPathToLspUri(file.path), position.line, position.character)
    }

    companion object {
        /** The platform's Rename action ID: the Refactor menu, the context menu and every keymap's Rename shortcut. */
        internal const val RENAME_ELEMENT_ACTION_ID = "RenameElement"

        /** Whether the event comes from a `.feature` editor, where Rename means Step Rename. */
        private fun appliesTo(e: AnActionEvent): Boolean =
            appliesTo(
                hasProject = e.project != null,
                hasEditor = e.getData(CommonDataKeys.EDITOR) != null,
                extension = e.getData(CommonDataKeys.VIRTUAL_FILE)?.extension)

        /** Pure form of the `.feature`-editor check, shared with [RenameFeatureStepAction]. */
        internal fun appliesTo(hasProject: Boolean, hasEditor: Boolean, extension: String?): Boolean =
            hasProject && hasEditor && isFeatureExtension(extension)

        /**
         * Wraps the action registered as Rename, once. Call after the action manager has started, by
         * which time Rider has registered its Rename; replacing the registration also updates the
         * menu groups that show it.
         */
        @Synchronized
        fun install() {
            val manager = ActionManager.getInstance()
            val current = manager.getAction(RENAME_ELEMENT_ACTION_ID) ?: return
            if (current is FeatureStepRenameElementAction) return
            manager.replaceAction(RENAME_ELEMENT_ACTION_ID, FeatureStepRenameElementAction(current))
            ReqnrollDebugLogger.info("FeatureStepRenameElementAction: wrapped ${current.javaClass.name} as $RENAME_ELEMENT_ACTION_ID")
        }

        /** Puts the wrapped action back, so unloading the plugin leaves Rider's own Rename registered. */
        @Synchronized
        fun uninstall() {
            val manager = ActionManager.getInstance()
            val current = manager.getAction(RENAME_ELEMENT_ACTION_ID) as? FeatureStepRenameElementAction ?: return
            manager.replaceAction(RENAME_ELEMENT_ACTION_ID, current.delegate)
        }
    }
}

/**
 * Puts [FeatureStepRenameElementAction] in place of the registered Rename when the first project
 * opens; later projects find it already wrapped. Runs on the EDT, since replacing the action updates
 * the menu groups that show it.
 */
class FeatureStepRenameElementInstaller : ProjectActivity {
    override suspend fun execute(project: Project) {
        withContext(Dispatchers.EDT) { FeatureStepRenameElementAction.install() }
    }
}

/** Restores Rider's own Rename before this plugin is unloaded without a restart. */
class FeatureStepRenameElementUnloadListener : DynamicPluginListener {
    override fun beforePluginUnload(pluginDescriptor: IdeaPluginDescriptor, isUpdate: Boolean) {
        if (pluginDescriptor.pluginId.idString == PLUGIN_ID) FeatureStepRenameElementAction.uninstall()
    }

    private companion object {
        /** This plugin's ID, as `plugin.xml` declares it. */
        const val PLUGIN_ID = "net.reqnroll.idesupport"
    }
}
