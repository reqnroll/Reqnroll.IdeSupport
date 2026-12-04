package net.reqnroll.idesupport.rider.lsp.project

import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.progress.ProcessCanceledException
import com.intellij.openapi.progress.runBlockingMaybeCancellable
import com.intellij.openapi.project.Project
import com.jetbrains.rider.model.GetProjectPropertiesArgs
import com.jetbrains.rider.model.GetProjectPropertyResult
import com.jetbrains.rider.model.RunnableProject
import com.jetbrains.rider.model.runnableProjectsModel
import com.jetbrains.rider.projectView.solution
import kotlinx.coroutines.withTimeoutOrNull
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import java.util.concurrent.CancellationException

/**
 * Reads a project's default namespace (its evaluated MSBuild `RootNamespace`) for the
 * `defaultNamespace` field of `reqnroll/projectLoaded`. The server puts the classes Define Steps
 * creates in that namespace, and uses the project name when the field is empty.
 *
 * The value comes from Rider's backend through `RunnableProjectsModel.getProjectProperties`, the
 * same call Rider's own `MSBuildEvaluator` makes for `$(Property)` macros in run configurations.
 * It is the evaluated property, so a `RootNamespace` set in `Directory.Build.props` or an import
 * counts, and an SDK-style project that sets none gets MSBuild's default, the project name.
 * The call is used directly rather than through `MSBuildEvaluator`, which reports a failed or
 * incomplete evaluation with `Logger.error`.
 */
internal object ProjectRootNamespace {
    private const val PROPERTY_NAME = "RootNamespace"

    /** How long [resolve] waits for the backend; the backend can be busy while a solution loads. */
    private const val TIMEOUT_MS = 5_000L

    /**
     * The trimmed `RootNamespace` of [runnableProject], or `""` when it cannot be read: the project
     * has no outputs (so no target framework to evaluate against), the backend fails or does not
     * answer within [TIMEOUT_MS], or the value is blank. `""` makes the server use the project name.
     *
     * Blocks while it waits for the backend: call it from a background thread, never the EDT. The
     * model declares this call async, so rd does not require the protocol (UI) thread to start it.
     */
    fun resolve(project: Project, runnableProject: RunnableProject): String {
        ApplicationManager.getApplication().assertIsNonDispatchThread()
        // Rider's MSBuildEvaluator identifies the target framework by its presentable name too.
        val tfm = runnableProject.projectOutputs.firstOrNull()?.tfm ?: return ""
        val args = GetProjectPropertiesArgs(runnableProject.projectFilePath, tfm.presentableName, listOf(PROPERTY_NAME))
        val projectFile = runnableProject.projectFilePath
        return try {
            // withTimeoutOrNull, not withTimeout: runBlockingMaybeCancellable rethrows a
            // TimeoutCancellationException that escapes the block as a ProcessCanceledException.
            val results = runBlockingMaybeCancellable {
                withTimeoutOrNull(TIMEOUT_MS) {
                    project.solution.runnableProjectsModel.getProjectProperties.startSuspending(args)
                }
            }
            if (results == null) {
                ReqnrollDebugLogger.verbose("RootNamespace: no answer for $projectFile within ${TIMEOUT_MS}ms; sending none")
                ""
            } else {
                fromEvaluatedProperties(results).also {
                    ReqnrollDebugLogger.verbose("RootNamespace: $projectFile -> '${it}'")
                }
            }
        } catch (e: ProcessCanceledException) {
            throw e
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            ReqnrollDebugLogger.verbose("RootNamespace: evaluation failed for $projectFile; sending none", e)
            ""
        }
    }

    /**
     * The trimmed `RootNamespace` value in [results], or `""` when it is missing or blank.
     * MSBuild property names are case-insensitive.
     */
    internal fun fromEvaluatedProperties(results: List<GetProjectPropertyResult>): String =
        results.firstOrNull { it.propertyName.equals(PROPERTY_NAME, ignoreCase = true) }
            ?.propertyValue
            ?.trim()
            .orEmpty()
}
