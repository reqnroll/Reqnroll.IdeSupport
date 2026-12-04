package net.reqnroll.idesupport.rider.lsp.project

import com.intellij.openapi.application.ApplicationManager
import com.intellij.openapi.progress.ProcessCanceledException
import com.intellij.openapi.project.Project
import com.jetbrains.rider.model.RdTargetFrameworkId
import com.jetbrains.rider.model.RunnableProject
import com.jetbrains.rider.model.runnableProjectsModel
import com.jetbrains.rider.projectView.solution
import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import net.reqnroll.idesupport.rider.lsp.ReqnrollNotificationSender
import net.reqnroll.idesupport.rider.lsp.protocol.PackageReferenceInfo
import net.reqnroll.idesupport.rider.lsp.protocol.ProjectFileEntry
import net.reqnroll.idesupport.rider.lsp.protocol.ProjectFileRole
import net.reqnroll.idesupport.rider.lsp.protocol.ProjectFilesKind
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollProjectFilesParams
import net.reqnroll.idesupport.rider.lsp.protocol.ReqnrollProjectLoadedParams
import java.io.File

/**
 * Builds and (re-)sends the `reqnroll/projectLoaded` + `reqnroll/projectFiles` baseline for every
 * project in [com.jetbrains.rider.model.RunnableProjectsModel]'s *current* snapshot, on demand.
 *
 * Shared by two call sites with different timing needs:
 *  - [ReqnrollRunnableProjectsListener]/[ReqnrollProjectFilesSync] call the individual
 *    `build*`/send helpers from their own `runnableProjectsModel.projects.advise(...)`
 *    subscriptions (fired on every subsequent change).
 *  - `ReqnrollLspServerSupportProvider.fileOpened` calls [pushForAllRunnableProjects] once, right
 *    after starting the LSP server, to close a race those `ProjectActivity`-based listeners can't
 *    close on their own: they run at *project open* (independent of any file being opened) and
 *    `advise` fires immediately with whatever the snapshot is *then* — almost always before the
 *    server has actually started, since server startup itself is gated on `fileOpened` for a
 *    `.feature`/`.cs` file (see `ReqnrollLspServerSupportProvider`). That first fire finds no
 *    running server (`ReqnrollNotificationSender` logs and silently drops it) and, unlike VS's
 *    equivalent preload problem, there is no follow-up guaranteed to happen soon: the `advise`
 *    subscription only fires again on the *next* runnable-projects-model change (e.g. a rebuild),
 *    which may never come in the same session. Re-reading the current snapshot with
 *    `.valueOrNull` (a plain field read, unlike `advise` — confirmed no `assertThreading` call via
 *    decompiling `RdOptionalProperty`/`OptProperty`, so this is safe to call from any thread,
 *    including directly and synchronously from `fileOpened`) and resending is a much smaller fix
 *    than porting VS's raw named-pipe side channel: the resend is safe/idempotent by design (the
 *    server treats a repeat baseline for an already-loaded project as an update, not a duplicate
 *    — mirrors VS's own `LspProjectPreloadPusher` doc comment).
 */
object ReqnrollProjectBaseline {
    /**
     * Sends a fresh `projectLoaded` + `projectFiles` baseline for every project currently in the
     * runnable-projects snapshot. The snapshot is read on the caller's thread; everything else runs
     * on a pooled thread, because `projectLoaded` waits for the backend to evaluate each project's
     * `RootNamespace` (see [ProjectRootNamespace]) and `sendProjectFilesBaseline` walks the disk,
     * and the caller's thread may be the EDT. Every `projectLoaded` is still sent before the
     * first `projectFiles` baseline.
     */
    fun pushForAllRunnableProjects(project: Project) {
        val runnableProjects = project.solution.runnableProjectsModel.projects.valueOrNull.orEmpty()
        if (runnableProjects.isEmpty()) return
        ApplicationManager.getApplication().executeOnPooledThread {
            sendEachIsolated(
                runnableProjects,
                isCancelled = { project.isDisposed },
                describe = { it.projectFilePath },
                project = project,
                failure = "projectLoaded",
            ) { runnableProject ->
                ReqnrollDebugLogger.verbose("pushForAllRunnableProjects: projectLoaded ${runnableProject.projectFilePath}")
                ReqnrollNotificationSender.sendProjectLoaded(project, buildProjectLoadedParams(project, runnableProject))
            }
            sendProjectFilesBaselines(project, runnableProjects)
        }
    }

    /**
     * Sends the `reqnroll/projectFiles` baseline for each of [runnableProjects] on a pooled
     * background thread: each baseline is a synchronous filesystem walk, which must not block the
     * caller's thread (typically the EDT). See [sendEachIsolated] for the per-project isolation.
     */
    fun sendProjectFilesBaselinesInBackground(project: Project, runnableProjects: List<RunnableProject>) {
        if (runnableProjects.isEmpty()) return
        ApplicationManager.getApplication().executeOnPooledThread {
            sendProjectFilesBaselines(project, runnableProjects)
        }
    }

    /** Sends the `reqnroll/projectFiles` baseline for each of [runnableProjects] on the calling thread; see [sendEachIsolated]. */
    private fun sendProjectFilesBaselines(project: Project, runnableProjects: List<RunnableProject>) {
        sendEachIsolated(
            runnableProjects,
            isCancelled = { project.isDisposed },
            describe = { it.projectFilePath },
            project = project,
        ) { sendProjectFilesBaseline(project, it) }
    }

    /**
     * Runs [send] for each of [items] in order, stopping as soon as [isCancelled] reports true
     * (the project was closed while the work was queued or running) and containing any exception
     * to the item that threw — logged as a Warning that names [failure]; platform cancellation
     * still propagates — so one unreadable project folder does not cost every later project its
     * baseline. `internal` and generic purely so it's unit-testable without a `Project` or
     * `RunnableProject`.
     */
    internal fun <T> sendEachIsolated(
        items: List<T>,
        isCancelled: () -> Boolean,
        describe: (T) -> String,
        project: Project? = null,
        failure: String = "projectFiles baseline",
        send: (T) -> Unit,
    ) {
        for (item in items) {
            if (isCancelled()) return
            try {
                send(item)
            } catch (e: ProcessCanceledException) {
                // Platform cancellation must propagate, never be logged as a failure.
                throw e
            } catch (e: Exception) {
                ReqnrollDebugLogger.warn("$failure failed for ${describe(item)}", e, project = project)
            }
        }
    }

    /**
     * Builds the `reqnroll/projectLoaded` params for a single [RunnableProject]. Asks the backend
     * for the project's `RootNamespace` and waits for the answer (see [ProjectRootNamespace]), so
     * call it from a background thread, never the EDT.
     */
    fun buildProjectLoadedParams(project: Project, runnableProject: RunnableProject): ReqnrollProjectLoadedParams {
        // Reqnroll test projects normally have a single output per TFM; multi-TFM projects are
        // a known follow-up (see ReqnrollProjectFilesParams.TargetFrameworkMoniker's own
        // "Phase 1 ignores TFM" note on the server side).
        val output = runnableProject.projectOutputs.firstOrNull()
        val projectFolder = File(runnableProject.projectFilePath).parent ?: ""

        return ReqnrollProjectLoadedParams(
            workspaceFolder = project.basePath ?: "",
            projectFile = runnableProject.projectFilePath,
            projectFolder = projectFolder,
            outputAssemblyPath = output?.exePath ?: "",
            targetFrameworkMoniker = targetFrameworkMoniker(runnableProject),
            // The namespace Define Steps puts new step-definition classes in. Not part of
            // RunnableProject, so it is read from the backend; "" when it cannot be read, and the
            // server then uses the project name.
            defaultNamespace = ProjectRootNamespace.resolve(project, runnableProject),
            // No dedicated Rider model class for resolved NuGet package references (Phase 0
            // finding) — reading obj/project.assets.json from disk is the planned follow-up
            // (see the plan doc's R5), not yet implemented.
            packageReferences = emptyList<PackageReferenceInfo>(),
        )
    }

    /**
     * The TFM this plugin reports for [runnableProject], in both `reqnroll/projectLoaded` and
     * `reqnroll/projectFiles`. The two must agree: the server keys a project's membership baseline on
     * (project file, TFM), so a `projectFiles` sent with a different TFM than the project registered
     * with is stored under a key the project never looks up — every per-project membership query then
     * falls back to a folder-prefix scan, which never sees files outside the project folder such as a
     * shared project's, so `projectFiles` must send the same TFM, never `""`.
     */
    fun targetFrameworkMoniker(runnableProject: RunnableProject): String =
        runnableProject.projectOutputs.firstOrNull()?.tfm?.let(::toClassicMoniker) ?: ""

    /** Builds and sends the `reqnroll/projectFiles` baseline (kind=BASELINE) for a single project. */
    fun sendProjectFilesBaseline(project: Project, runnableProject: RunnableProject) {
        val projectFile = runnableProject.projectFilePath
        val files = buildProjectFileEntries(projectFile) ?: return

        ReqnrollDebugLogger.verbose("projectFiles baseline: $projectFile (${files.size} file(s))")
        ReqnrollNotificationSender.sendProjectFiles(
            project,
            ReqnrollProjectFilesParams(
                projectFile = projectFile,
                targetFrameworkMoniker = targetFrameworkMoniker(runnableProject),
                kind = ProjectFilesKind.BASELINE,
                files = files,
            ),
        )
    }

    /**
     * The feature/binding files of [projectFile]: everything under its folder, plus the files it
     * compiles from the shared projects it imports — those live outside its folder by
     * definition, so the walk alone never finds them. The walk skips the project's own `bin/` and
     * `obj/` (see [isBuildOutput]) and tool folders anywhere below it (see [isSkippedFolder]); a
     * folder it cannot read is skipped rather than failing the walk. Null when [projectFile] has no
     * parent folder. `internal` purely so it's unit-testable without a `Project` fixture.
     */
    internal fun buildProjectFileEntries(projectFile: String): List<ProjectFileEntry>? {
        val folder = File(projectFile).parent ?: return null
        val folderFiles = File(folder).walkTopDown()
            .onEnter { dir -> !isBuildOutput(dir.path, folder) && !isSkippedFolder(dir.name) }
            .onFail { dir, e -> ReqnrollDebugLogger.verbose("projectFiles baseline: skipped unreadable folder ${dir.path}: ${e.message}") }
            .filter { it.isFile }
            .map { it.path }
            .toList()
        // A shared project can sit inside the importing project's folder; drop what the walk
        // already found. Case-insensitive only here: a .projitems may spell a path in a different
        // case than the disk, while the walk's own paths must stay distinct on case-sensitive
        // filesystems.
        val folderKeys = folderFiles.mapTo(HashSet()) { it.lowercase() }
        val sharedFiles = SharedProjectItems.getImportedFiles(projectFile)
            .filter { it.lowercase() !in folderKeys }
        if (sharedFiles.isNotEmpty()) {
            ReqnrollDebugLogger.verbose("projectFiles baseline: $projectFile imports ${sharedFiles.size} shared-project file(s)")
        }

        return (folderFiles + sharedFiles)
            .mapNotNull { path -> ProjectFileRole.classify(path)?.let { role -> ProjectFileEntry(path, role) } }
    }

    /**
     * Folder names the baseline walk never enters, at any depth: package-manager and VCS
     * folders that can hold tens of thousands of files and never contain a project's own feature
     * or binding files. Case-insensitive, like the rest of this plugin's path matching.
     */
    private val skippedFolderNames = setOf("node_modules", ".git")

    internal fun isSkippedFolder(name: String): Boolean =
        skippedFolderNames.any { it.equals(name, ignoreCase = true) }

    /**
     * Whether [path] is, or is inside, [projectFolder]'s `bin/` or `obj/` — MSBuild's default
     * `BaseOutputPath`/`BaseIntermediateOutputPath`, which default item globs exclude and VS's DTE
     * never lists. Without this Rider's membership included generated sources such as
     * `obj/…/<Project>.AssemblyInfo.cs` and `<Project>.GlobalUsings.g.cs`, which the server then
     * Roslyn-reconciled as binding files on every registry change for no result. Only the
     * project-root `bin`/`obj` count: a `bin` folder deeper down is ordinary source.
     * Case-insensitive, like the rest of this plugin's path matching.
     */
    internal fun isBuildOutput(path: String, projectFolder: String): Boolean {
        // Both "/" (VFileEvent.path) and "\\" (File.path on Windows) spellings arrive here:
        // compare in "/" form.
        val normalizedPath = path.replace('\\', '/')
        val normalizedFolder = projectFolder.replace('\\', '/').trimEnd('/')
        return listOf("bin", "obj").any { name ->
            val outputDir = "$normalizedFolder/$name"
            normalizedPath.equals(outputDir, ignoreCase = true) ||
                normalizedPath.startsWith("$outputDir/", ignoreCase = true)
        }
    }

    /**
     * Builds the classic MSBuild target framework moniker (e.g. `.NETCoreApp,Version=v9.0`) the
     * server's [Reqnroll.IdeSupport.Common.ProjectSystem.TargetFrameworkMoniker] parser expects.
     *
     * [RdTargetFrameworkId.getShortName] was assumed (unverified) to hold a `net9.0`-style short
     * name, but a live devcontainer run showed the server receiving the literal string
     * `.NETCoreApp` for a net9.0 sample project — confirmed via decompiling
     * `RdTargetFrameworkId`'s real bytecode that `shortName` does not reliably hold that format.
     * `isNetCoreApp`/`isNetFramework`/`version` are typed fields on the same model class, so build
     * the moniker from those directly instead of trusting an unverified string.
     */
    internal fun toClassicMoniker(tfm: RdTargetFrameworkId): String {
        val version = tfm.version
        return when {
            tfm.isNetCoreApp -> ".NETCoreApp,Version=v${version.major}.${version.minor}"
            tfm.isNetFramework -> ".NETFramework,Version=v${version.major}.${version.minor}.${version.patch}"
            else -> tfm.shortName
        }
    }
}
