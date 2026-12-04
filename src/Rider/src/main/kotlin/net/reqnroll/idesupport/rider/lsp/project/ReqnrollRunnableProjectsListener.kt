package net.reqnroll.idesupport.rider.lsp.project

import com.intellij.openapi.project.Project
import com.intellij.openapi.rd.createLifetime
import com.intellij.openapi.application.EDT
import com.intellij.openapi.startup.ProjectActivity
import com.intellij.util.concurrency.SequentialTaskExecutor
import com.jetbrains.rider.model.runnableProjectsModel
import com.jetbrains.rider.projectView.solution
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.ReqnrollNotificationSender
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollProjectLoadedParams
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollProjectUnloadedParams
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong

/**
 * Feeds `reqnroll/projectLoaded`/`reqnroll/projectUnloaded` from Rider's own runnable-projects
 * model — [docs/Rider-Project-Document-Sync-Implementation-Plan.md] Phase 2. Confirmed via
 * decompiling Rider 2024.3.5's actual bundled classes (product.jar):
 * `project.solution.runnableProjectsModel.projects` is an `IOptProperty<List<RunnableProject>>`
 * (RD reactive property) already exposing TFM + output assembly path via
 * `RunnableProject.projectOutputs` — no RD protocol submodule needed (Phase 0 finding).
 *
 * One reactive subscription covers all three of the plan's originally-separate event sources:
 * `advise` fires immediately with the current value on subscribe (→ initial flush on project
 * open, no separate "SendInitialProjectsAsync"-equivalent needed) and again on every subsequent
 * change, including whatever Rider's backend does on rebuild (→ no separate build-completion
 * listener needed either, assuming the backend actually re-pushes this model post-build —
 * simpler than the plan's original guess of needing `RunnableProjectListener`, which turned out
 * to be Rider's own internal gutter-icon-refresh listener, not a public extension point).
 *
 * `advise` only ever hands us the *current full list* — there's no per-project add/remove
 * callback — so project removal is detected by diffing against the previous snapshot.
 *
 * Rider's backend recomputes `runnableProjectsModel.projects` repeatedly while a solution is still
 * settling (restore, target-framework resolution, etc.) — confirmed live: over a dozen re-fires
 * within a few hundred milliseconds of opening a solution, each handing back an *identical* project
 * list. Since `advise` gives no "did anything change" signal of its own, `projectLoaded` is only
 * actually (re-)sent when the built params for that project file differ from the last ones sent —
 * cheap since [ReqnrollProjectLoadedParams] is a data class — otherwise every recompute would
 * re-trigger the server's full Roslyn rediscovery/binding-registry replacement for no reason.
 */
class ReqnrollRunnableProjectsListener : ProjectActivity {
    override suspend fun execute(project: Project) {
        val lifetime = project.createLifetime()
        val tracker = ProjectLoadedTracker()
        // Building projectLoaded params waits for the backend (the project's RootNamespace, see
        // ProjectRootNamespace), so the sends run on one background thread, in the order the
        // snapshots arrived, and only for the latest snapshot.
        val executor = SequentialTaskExecutor.createSequentialApplicationPoolExecutor("Reqnroll projectLoaded")
        val queue = LatestSnapshotQueue { executor.execute(it) }

        // RD reactive properties assert they're advised from the UI thread — a plain background
        // ProjectActivity coroutine isn't, and .advise() throws IllegalStateException("Wrong thread
        // ...") without hopping onto the EDT first.
        withContext(Dispatchers.EDT) {
            project.solution.runnableProjectsModel.projects.advise(lifetime) { runnableProjects ->
                val current = runnableProjects.orEmpty()
                val currentFiles = current.map { it.projectFilePath }.toSet()
                // Taken here, on the EDT, so tickets follow the order advise() fired in even when
                // the deferred actions below run in another order.
                val ticket = queue.newTicket()

                // advise() fires immediately at project open, independent of and almost always
                // before the server itself is started (see ReqnrollLspServerReadiness) — defer the
                // actual sends rather than dropping them straight into the server's face. Both
                // halves of tracker's state are updated inside this same deferred block (not one
                // synchronously outside it, as an earlier version did) so a second advise() firing
                // before the first's deferred action has run can't read half-updated tracking state.
                ReqnrollLspServerReadiness.runWhenRunning(project) {
                    queue.runIfLatest(ticket) {
                        if (project.isDisposed) return@runIfLatest
                        tracker.removedSince(currentFiles).forEach { removedFile ->
                            ReqnrollDebugLogger.verbose("projectUnloaded: $removedFile")
                            ReqnrollNotificationSender.sendProjectUnloaded(project, ReqnrollProjectUnloadedParams(removedFile))
                        }

                        ReqnrollProjectBaseline.sendEachIsolated(
                            current,
                            isCancelled = { project.isDisposed },
                            describe = { it.projectFilePath },
                            project = project,
                            failure = "projectLoaded",
                        ) { runnableProject ->
                            val params = ReqnrollProjectBaseline.buildProjectLoadedParams(project, runnableProject)
                            if (!tracker.shouldSend(runnableProject.projectFilePath, params)) return@sendEachIsolated

                            ReqnrollDebugLogger.verbose("projectLoaded: ${runnableProject.projectFilePath}")
                            ReqnrollNotificationSender.sendProjectLoaded(project, params)
                        }
                    }
                }
            }
        }
    }
}

/**
 * Runs work for a stream of snapshots on the executor it is given, skipping the work for any
 * snapshot a newer one has replaced. [ReqnrollRunnableProjectsListener] gets the same project list
 * many times in a row while a solution loads; with this, the backend is asked for each project's
 * namespace once for the latest list rather than once per list. Given a sequential executor, the
 * work also never overlaps. The executor is a parameter so tests can run the work by hand.
 */
internal class LatestSnapshotQueue(private val execute: (Runnable) -> Unit) {
    private val latest = AtomicLong()

    /** A ticket for a new snapshot; every ticket handed out earlier is now out of date. */
    fun newTicket(): Long = latest.incrementAndGet()

    /** Queues [work], which runs only if no newer ticket than [ticket] has been handed out by the time it starts. */
    fun runIfLatest(ticket: Long, work: () -> Unit) {
        execute(Runnable { if (latest.get() == ticket) work() })
    }
}

/**
 * Tracks, per project file path, the last [ReqnrollProjectLoadedParams] actually sent — so
 * [ReqnrollRunnableProjectsListener] only resends `projectLoaded` when something genuinely
 * changed (see its class doc: `advise()` re-fires with an *identical* list many times while a
 * solution settles) and can detect removals by diffing against the previous snapshot. Pure and
 * platform-independent so this diffing logic is unit-testable without an RD reactive-property
 * fixture.
 */
internal class ProjectLoadedTracker {
    // The listener only touches it from its sequential executor, but every operation is still a
    // single atomic map call, so it stays safe for callers on several threads.
    private val lastSentParams = ConcurrentHashMap<String, ReqnrollProjectLoadedParams>()

    /**
     * Returns project file paths that were previously tracked but are absent from [currentFiles], and stops tracking them.
     * Each path is reported by exactly one caller even when calls race: only the caller whose `remove` succeeds reports it.
     */
    fun removedSince(currentFiles: Set<String>): Set<String> =
        lastSentParams.keys.filter { it !in currentFiles && lastSentParams.remove(it) != null }.toSet()

    /**
     * Returns `true` (and records [params] as sent) only if [params] differs from what was last sent for [projectFilePath].
     * The compare and the update are one atomic `put`, so concurrent calls with equal params yield `true` at most once.
     */
    fun shouldSend(projectFilePath: String, params: ReqnrollProjectLoadedParams): Boolean =
        lastSentParams.put(projectFilePath, params) != params
}
