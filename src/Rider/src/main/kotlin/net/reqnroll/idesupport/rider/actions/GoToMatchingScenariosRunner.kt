package net.reqnroll.idesupport.rider.actions

import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.progress.ProgressIndicator
import com.intellij.openapi.progress.ProgressManager
import com.intellij.openapi.progress.Task
import com.intellij.openapi.project.Project
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.LspRequestResult
import net.reqnroll.idesupport.rider.lsp.ReqnrollRequestSender
import net.reqnroll.idesupport.rider.lsp.noAnswerMessage
import net.reqnroll.idesupport.rider.lsp.valueOrNull
import net.reqnroll.idesupport.rider.lsp.protocol.FindMatchingScenariosResponse
import net.reqnroll.idesupport.rider.lsp.protocol.MatchingScenarioLocation

/**
 * Shared "run `reqnroll/findMatchingScenarios` then navigate" logic for the hook-match-count
 * CodeVision lens's click action — the inverse of [GoToHooksRunner]. Only ever
 * invoked from a CodeLens click with the lens's own attribute location, so unlike
 * [GoToHooksRunner] (also reachable from a dedicated caret-position action) there's no separate
 * `AnAction`/menu entry here.
 */
object GoToMatchingScenariosRunner {
    /** Runs the request on a background task and navigates (or shows a chooser) once it completes. */
    fun runAndShow(project: Project, uri: String, line: Int, character: Int) {
        ReqnrollDebugLogger.info("GoToMatchingScenariosRunner: invoked for $uri at $line:$character", project = project)
        ProgressManager.getInstance().run(object : Task.Backgroundable(
            project, "Reqnroll: Finding Matching Scenarios", true) {
            override fun run(indicator: ProgressIndicator) {
                val result = ReqnrollRequestSender.findMatchingScenarios(project, uri, line, character)
                ReqnrollDebugLogger.info(
                    "GoToMatchingScenariosRunner: ${result.valueOrNull()?.scenarios?.size?.let { "$it scenario(s) returned" } ?: "no answer: $result"}", project = project)
                ApplicationManager.getApplication().invokeLater {
                    if (project.isDisposed) return@invokeLater
                    showResult(project, result)
                }
            }
        })
    }

    private fun showResult(project: Project, result: LspRequestResult<FindMatchingScenariosResponse>) {
        val response = result.valueOrNull()
        if (response == null) {
            ReqnrollNotify.error(project, result.noAnswerMessage, "Go to Matching Scenarios")
            return
        }

        if (response.scenarios.isEmpty()) {
            ReqnrollNotify.info(project, "This hook has no matching scenarios.", "Go to Matching Scenarios")
            return
        }

        ReqnrollResultPopup.show(
            project,
            matchingScenariosTitle(response.scenarios.size),
            response.scenarios,
            render = { item -> renderLabel(item) },
            onChosen = { item -> navigate(project, item) },
        )
    }

    private fun navigate(project: Project, item: MatchingScenarioLocation) =
        ReqnrollResultPopup.navigateToUri(project, item.uri, item.startLine, item.startChar)

    /**
     * Wording matches the VS and VS Code clients' equivalent surfaces verbatim ("1 matching
     * scenario" / "N matching scenarios") rather than this plugin's usual "N Thing(s)" title
     * convention (see FindStepUsagesRunner) — deliberately unified across all three IDEs for this
     * one picker. `internal` (rather than private) purely so it's unit-testable without an
     * AnAction/platform fixture, matching [renderLabel].
     */
    internal fun matchingScenariosTitle(count: Int): String =
        if (count == 1) "1 matching scenario" else "$count matching scenarios"

    /** `internal` (rather than private) purely so it's unit-testable without an AnAction/platform fixture. */
    internal fun renderLabel(item: MatchingScenarioLocation): String {
        val name = item.scenarioName.ifBlank { "(untitled)" }
        val kind = if (item.isOutline) "Scenario Outline" else "Scenario"
        return "[$kind] $name"
    }
}
