package net.reqnroll.idesupport.rider.actions

import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.progress.ProgressIndicator
import com.intellij.openapi.progress.ProgressManager
import com.intellij.openapi.progress.Task
import com.intellij.openapi.project.Project
import com.intellij.openapi.ui.Messages
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.ReqnrollNotificationSender
import net.reqnroll.idesupport.rider.lsp.ReqnrollRequestSender
import net.reqnroll.idesupport.rider.lsp.noAnswerMessage
import net.reqnroll.idesupport.rider.lsp.valueOrNull
import net.reqnroll.idesupport.rider.lsp.RenameOutcome
import net.reqnroll.idesupport.rider.lsp.isDocumentStale
import net.reqnroll.idesupport.rider.lsp.protocol.RenameAppliedParams
import net.reqnroll.idesupport.rider.lsp.protocol.RenameTargetItem
import net.reqnroll.idesupport.rider.lsp.protocol.SelectRenameTargetParams
import org.eclipse.lsp4j.Position

/**
 * Shared "disambiguate, prompt, rename" logic for [RenameFeatureStepAction]/[RenameCSharpStepAction]
 * — the Rider-side surface for the Step Rename refactoring. Mirrors VS's
 * `RenameStepCommand`/VS Code's `renameDisambiguation.ts`: `reqnroll/renameTargets` picks the
 * candidate binding (skipping straight past `textDocument/prepareRename` and seeding the prompt
 * from the target's own `expression` field, exactly like VS's command does), then
 * `reqnroll/selectRenameTarget` records the choice before `textDocument/rename` builds the edit.
 *
 * Rider has no native rename bridge (confirmed by decompiling `LspServerDescriptor`) and the
 * server does not proactively push `workspace/applyEdit` to non-VS clients, so the returned
 * `WorkspaceEdit` is applied locally via [RenameWorkspaceEditApplier].
 */
object RenameStepRunner {
    fun run(project: Project, uri: String, line: Int, character: Int) {
        ReqnrollDebugLogger.info("RenameStepRunner: invoked for $uri at $line:$character", project = project)
        ProgressManager.getInstance().run(object : Task.Backgroundable(
            project, "Reqnroll: Renaming Step", true) {
            override fun run(indicator: ProgressIndicator) {
                val result = ReqnrollRequestSender.renameTargets(project, uri, line, character)
                val response = result.valueOrNull()

                if (response == null) {
                    showOnEdt(project) {
                        ReqnrollNotify.error(project, result.noAnswerMessage, "Rename Step")
                    }
                    return
                }

                if (response.targets.isEmpty()) {
                    showOnEdt(project) {
                        ReqnrollNotify.info(project, "No renameable step at this position.", "Rename Step")
                    }
                    return
                }

                if (response.targets.size == 1) {
                    continueWithTarget(project, uri, line, character, response.targets[0])
                    return
                }

                // Ambiguous: JBPopupFactory's chooser is non-modal — onChosen fires asynchronously
                // on the EDT once the user picks, so the rest of the flow must resume from there
                // (hopping back to a background thread for the LSP calls) rather than blocking this
                // Task.Backgroundable's thread waiting for a synchronous return.
                ApplicationManager.getApplication().invokeLater {
                    if (project.isDisposed) return@invokeLater
                    ReqnrollResultPopup.show(
                        project,
                        "${response.targets.size} Matching Binding(s)",
                        response.targets,
                        render = { it.label },
                        onChosen = { target ->
                            ApplicationManager.getApplication().executeOnPooledThread {
                                continueWithTarget(project, uri, line, character, target)
                            }
                        },
                    )
                }
            }
        })
    }

    /** Runs on a background thread: records the selection, prompts for the new expression, sends the rename request, and applies the resulting edit. */
    private fun continueWithTarget(
        project: Project,
        uri: String,
        line: Int,
        character: Int,
        target: RenameTargetItem,
    ) {
        ReqnrollNotificationSender.sendSelectRenameTarget(
            project,
            SelectRenameTargetParams(
                uri,
                version = 0,
                attributeIndex = target.attributeIndex,
                position = Position(line, character),
            ),
        )

        var input: String? = null
        showOnEdt(project) {
            input = Messages.showInputDialog(
                project, "Enter the new step expression:", "Rename Step", null, target.expression, null)
        }
        val newExpression = if (isValidNewExpression(target.expression, input)) input else null
        if (newExpression == null) return

        // Captured here, immediately before the request — NOT when the action was invoked.
        //
        // The server computes the edit's offsets fresh inside `textDocument/rename`, from its own
        // current view of the document, and that request is dispatched on its Serial lane, so any
        // didChange the user made while the modal was open has already been applied to the state
        // those offsets came from. The window where the document can still shift out from under
        // them is therefore only the request's own round trip — not the arbitrarily long stretch
        // the modal dialog was open for.
        //
        // Spanning the modal would fire on changes that could not invalidate the edit, and
        // (via a stamp bumped by a VFS reload rather than a real edit) on changes that had not
        // happened at all — discarding the user's rename and leaving the server's registry
        // describing a step present in no file, since the discard went unreported.
        val requestModificationStamp =
            RenameWorkspaceEditApplier.documentForUriWithoutRefresh(uri)?.modificationStamp

        val outcome = ReqnrollRequestSender.rename(project, uri, line, character, newExpression)
        val edit = when (outcome) {
            // A server rejection (-32803) the user can fix: its reason, in the shared modal.
            is RenameOutcome.Rejected -> {
                showOnEdt(project) {
                    ReqnrollNotify.editRejected(project, outcome.message, "Rename Step")
                }
                return
            }
            is RenameOutcome.Failed -> {
                showOnEdt(project) {
                    ReqnrollNotify.error(project, outcome.message, "Rename Step")
                }
                return
            }
            is RenameOutcome.Success -> outcome.edit
        }

        ApplicationManager.getApplication().invokeLater {
            if (project.isDisposed) return@invokeLater
            if (isDocumentStale(
                    RenameWorkspaceEditApplier.documentForUriWithoutRefresh(uri)?.modificationStamp,
                    requestModificationStamp,
                )
            ) {
                ReqnrollDebugLogger.warn(
                    "RenameStepRunner: $uri changed while the rename request was in flight; " +
                        "discarding the edit to avoid applying it at stale offsets.",
                        project = project,
                )
                // The server has staged the binding-registry/match-cache updates this edit implies
                // and is waiting to hear whether we applied it. Reporting the discard drops them;
                // staying silent would leave the registry describing a step expression
                // present in no file — "0 step usages" plus unbound-step diagnostics surviving a
                // rebuild and a close/reopen.
                reportRenameApplied(project, uri, applied = false)
                showOnEdt(project) {
                    ReqnrollNotify.error(
                        project,
                        "The file changed while the rename was being prepared. Please try again.",
                        "Rename Step",
                    )
                }
                return@invokeLater
            }
            val applied = RenameWorkspaceEditApplier.apply(project, edit)
            if (!applied) {
                ReqnrollDebugLogger.warn(
                    "RenameStepRunner: the rename edit for $uri was not applied in full; " +
                        "reporting renameApplied=false so the server drops the staged update.",
                        project = project,
                )
            }
            reportRenameApplied(project, uri, applied = applied)
            if (!applied) {
                // Already on the EDT here (this runs inside invokeLater), so the modal can be shown
                // directly -- unlike the background-thread call sites, which go through showOnEdt.
                ReqnrollNotify.error(
                    project,
                    "The rename was not applied: a target file is read-only, or writing it failed. " +
                        "Check the files' permissions and try again.",
                    "Rename Step",
                )
            }
        }
    }

    /**
     * Tells the server whether the returned edit was applied, so it can commit or drop the cache
     * updates it staged.
     *
     * Dispatched off the EDT because both call sites sit inside the `invokeLater` block that owns
     * the document write — matching every other notification in this flow, which is sent from a
     * pooled thread. Nothing waits on the result, so there is no ordering requirement against the
     * write command itself.
     */
    private fun reportRenameApplied(project: Project, uri: String, applied: Boolean) {
        ApplicationManager.getApplication().executeOnPooledThread {
            if (project.isDisposed) return@executeOnPooledThread
            ReqnrollDebugLogger.verbose("RenameStepRunner: reporting renameApplied=$applied for $uri")
            ReqnrollNotificationSender.sendRenameApplied(project, RenameAppliedParams(uri, applied))
        }
    }

    /** True when [input] is a non-blank change from [currentExpression] — i.e. not a cancel/no-op. */
    internal fun isValidNewExpression(currentExpression: String, input: String?): Boolean =
        !input.isNullOrBlank() && input != currentExpression

    private fun showOnEdt(project: Project, block: () -> Unit) {
        ApplicationManager.getApplication().invokeAndWait {
            if (!project.isDisposed) block()
        }
    }
}
