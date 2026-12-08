import org.gradle.internal.os.OperatingSystem
import org.gradle.kotlin.dsl.support.serviceOf
import org.gradle.process.ExecOperations
import org.jetbrains.changelog.markdownToHTML
import org.jetbrains.intellij.platform.gradle.TestFrameworkType
import org.jetbrains.intellij.platform.gradle.tasks.PrepareSandboxTask
import org.jetbrains.intellij.platform.gradle.tasks.VerifyPluginTask
import org.jetbrains.kotlin.gradle.dsl.JvmDefaultMode
import org.jetbrains.kotlin.gradle.dsl.KotlinVersion

plugins {
    kotlin("jvm") version "2.5.0"
    id("org.jetbrains.intellij.platform") version "2.20.1"
    // Only for markdownToHTML, which turns the release notes into the HTML plugin.xml's change notes need.
    id("org.jetbrains.changelog") version "2.5.0"
}

group = providers.gradleProperty("pluginGroup").get()

// ── Which Rider release this build targets ──
//
// One setting, `riderSdkVersion` (gradle.properties), decides everything: the Rider the Kotlin code compiles
// and tests against, the sandbox `runIde` starts, the only IDE verifyPlugin checks, the SDK the backend module
// is compiled against, and the since/until range ("2026.3.0.2" -> wave 263, so 263 .. 263.*). The range is a
// closed one-release range on purpose: the backend is binary-tied to its release, and an open upper bound
// would let Rider install the plugin on a newer release nothing was built or tested against. Building against
// one release also keeps the build to a single Rider download.
//
// Every build bundles the .NET backend module (see "Rider backend module" below), so there is one plugin per
// release and its version carries the wave.
val requestedTaskNames: List<String> = gradle.startParameter.taskNames.map { it.substringAfterLast(':') }
val riderSdkVersion: String = providers.gradleProperty("riderSdkVersion").get()

/** The build-number prefix of a Rider release: 2026.2.3.1 -> 262 (two-digit year, then the release number). */
fun riderWaveOf(sdkVersion: String): String {
    val match = Regex("""^(\d{4})\.(\d+)""").find(sdkVersion)
        ?: error("riderSdkVersion '$sdkVersion' does not look like a Rider release such as 2026.2.3.1")
    return "${match.groupValues[1].toInt() - 2000}${match.groupValues[2]}"
}

val riderWave = riderWaveOf(riderSdkVersion)
listOf("pluginSinceBuild", "pluginUntilBuild", "platformVersion").forEach { name ->
    require(name !in gradle.startParameter.projectProperties) {
        "-P$name is no longer supported: the build targets the one Rider release riderSdkVersion names " +
            "($riderSdkVersion, wave $riderWave). Pass -PriderSdkVersion=<release> to target another."
    }
}
require("withBackend" !in gradle.startParameter.projectProperties) {
    "-PwithBackend is no longer supported: every build bundles the backend module. Pass -PbackendBuildDir=<dir> " +
        "to bundle an already-built module instead of compiling it."
}

// CI passes -PpluginVersion=<ReqnrollIdeSupportMainVersion>.<run number>. A local build falls back to the
// same <ReqnrollIdeSupportMainVersion>.99999 that build/Version.props gives the .NET projects, so a local
// install always sorts newer than any CI build. The Rider wave is appended, since the plugin
// (through its backend module) is built for that one release, so each release's upload of the same plugin ID has
// its own version.
val basePluginVersion: String = providers.gradleProperty("pluginVersion").orNull
    ?: run {
        val versionProps = rootDir.resolve("../../build/Version.props").readText()
        val mainVersion = Regex("<ReqnrollIdeSupportMainVersion>([^<]+)</ReqnrollIdeSupportMainVersion>")
            .find(versionProps)?.groupValues?.get(1)?.trim()
            ?: error("ReqnrollIdeSupportMainVersion not found in build/Version.props")
        val buildNumber = Regex("<ReqnrollIdeSupportBuildNumber[^>]*>([^<]+)</ReqnrollIdeSupportBuildNumber>")
            .find(versionProps)?.groupValues?.get(1)?.trim()
            ?: error("ReqnrollIdeSupportBuildNumber default not found in build/Version.props")
        "$mainVersion.$buildNumber"
    }
val pluginVersionValue: String = "$basePluginVersion.$riderWave"
version = pluginVersionValue

repositories {
    mavenCentral()
    intellijPlatform {
        defaultRepositories()
    }
}

dependencies {
    intellijPlatform {
        rider(riderSdkVersion) {
            // Rider isn't distributed through the installer channel the plugin defaults to;
            // useInstaller = true (the default) triggers "not supported" at sync/build time.
            useInstaller = false
        }
        // Platform modules the plugin compiles against that newer Rider releases ship as separate module jars,
        // outside the default compile classpath: `Project.solution` (com.jetbrains.rider.projectView), the
        // debugger API (com.intellij.xdebugger, a product module since 2026.3) and the spellchecker API. At run time
        // all three are part of the Rider product, which plugin.xml depends on.
        bundledModule("intellij.rider.rdclient.dotnet")
        bundledModule("intellij.platform.debugger")
        bundledModule("intellij.spellchecker")
        // instrumentationTools() was a compatibility helper for the 1.x plugin, removed in 2.12.0 --
        // build/test/verify now pull the required instrumentation dependencies automatically.

        // Unlocks com.intellij.testFramework.fixtures.BasePlatformTestCase (issue #566) for tests
        // that need a real Project/PsiFile/VirtualFile/Editor fixture — e.g. confirming .feature
        // actually resolves to ReqnrollFeatureFileType through plugin.xml, not just via direct
        // class references, which is the class of bug (a plugin.xml wiring typo) verifyPlugin
        // doesn't catch. Adds com.jetbrains.intellij.platform:test-framework.
        testFramework(TestFrameworkType.Platform)
    }

    // The Cucumber Gherkin parser, which the feature-file lexer and tree parser walk (see
    // src/main/java/io/cucumber/gherkin/GherkinSyntaxWalker.java). Keep this on the same version as the
    // `Gherkin` NuGet package the language server uses (src/Core and src/LSP csproj files), so the editor and
    // the server agree on the grammar and on every dialect's keywords. Its `messages` and `jspecify`
    // dependencies come along transitively. Dependabot ignores this package (.github/dependabot.yml): move
    // it by hand, together with the NuGet package.
    implementation("io.cucumber:gherkin:39.1.0")

    // Plain JUnit5 (kotlin.test assertions on the JUnit5 engine) for pure-logic unit tests that
    // don't need an IntelliJ Platform fixture — see src/test/kotlin.
    testImplementation(kotlin("test-junit5"))

    // BasePlatformTestCase extends the JUnit3-style junit.framework.TestCase. test-framework
    // (added via testFramework(TestFrameworkType.Platform) above) doesn't put junit:junit on the
    // compile classpath transitively -- compileTestKotlin fails with "Cannot access
    // 'junit.framework.TestCase' which is a supertype" without this explicit dependency.
    testImplementation("junit:junit:4.13.2")

    // BasePlatformTestCase (brought in by testFramework(TestFrameworkType.Platform) above) is a
    // JUnit3-style TestCase, which JUnit5's Jupiter engine (useJUnitPlatform(), configured below)
    // can't run on its own — the vintage engine bridges JUnit3/4-style tests onto the JUnit
    // Platform runner so both styles run side by side via a single `./gradlew test`. Pinned to the
    // same 5.10.1 line as the already-resolved junit-jupiter-api/junit-platform-launcher so all
    // JUnit Platform components agree on one release.
    testRuntimeOnly("org.junit.vintage:junit-vintage-engine:6.1.3")
}

kotlin {
    jvmToolchain(21)

    // The plugin runs against the IDE's own bundled Kotlin runtime (kotlin.stdlib.default.dependency
    // = false, gradle.properties), not a copy we ship -- so compiled bytecode must not reference
    // stdlib/coroutines symbols newer than what the targeted Rider bundles. Compiling at the default
    // (compiler-version) API/language level with kotlin("jvm") 2.4.x once emitted a reference to
    // kotlin.coroutines.jvm.internal.SpillingKt (a suspend-fn codegen helper added after 2.0) that an
    // older Rider didn't have, which verifyPlugin caught as a COMPATIBILITY_PROBLEMS NoSuchClassError
    // risk. Pinned to 2.3, the oldest level the Kotlin 2.5 compiler does not deprecate; raising it is safe
    // only up to the Kotlin version riderSdkVersion's Rider bundles, which verifyPlugin checks.
    compilerOptions {
        apiVersion.set(KotlinVersion.KOTLIN_2_3)
        languageVersion.set(KotlinVersion.KOTLIN_2_3)
        // The platform's interfaces declare real default methods; without this Kotlin generates
        // bridge overrides for every one of them in each implementing class, which makes plugin
        // classes "override" internal and deprecated platform methods they never mention.
        jvmDefault.set(JvmDefaultMode.NO_COMPATIBILITY)
    }
}

tasks.test {
    useJUnitPlatform()

    // Tests that start the platform (BasePlatformTestCase) make Rider look for a .NET runtime while it loads path
    // macros. The Rider artifact Gradle downloads bundles none, so Rider runs its dotnet-sdk.cmd bootstrap script,
    // which downloads a .NET SDK and runs `dotnet fsi`; on the Linux CI runner that exits non-zero, Rider logs it as
    // an error, and the test logger fails the test. Pointing Rider at the machine's own dotnet skips the script.
    // Without a dotnet on PATH nothing is set and Rider falls back to the script as before.
    val dotnetName = if (OperatingSystem.current().isWindows) "dotnet.exe" else "dotnet"
    val machineDotnet = System.getenv("PATH").orEmpty().split(File.pathSeparator)
        .filter { it.isNotBlank() }
        .map { File(it, dotnetName) }
        .firstOrNull { it.isFile }
    if (machineDotnet != null) {
        systemProperty("rider.backend.dotnet.runtime.path", machineDotnet.canonicalPath)
    }
}

intellijPlatform {
    pluginConfiguration {
        id = providers.gradleProperty("pluginId")
        // Not "... for Rider": the Plugin Verifier rejects a plugin name containing the IDE name (same
        // rule as for the plugin ID, see gradle.properties). Rider's plugin list is Rider-only anyway.
        name = "Reqnroll Extension (Preview)"
        version = pluginVersionValue

        // The JetBrains Marketplace "What's New": the Rider and "All IDEs" entries of the latest version in the
        // repository's CHANGELOG.md, as Markdown that tools/Changelog.ps1 writes (CI runs it before building:
        // `Export -Ide Rider -Version Latest`). Read from -PchangeNotesFile, by default
        // build/release-notes/CHANGELOG.md; without that file the plugin has no change notes.
        changeNotes = providers.gradleProperty("changeNotesFile")
            .orElse("build/release-notes/CHANGELOG.md")
            .flatMap { providers.fileContents(layout.projectDirectory.file(it)).asText }
            // Drop the "# Changelog for Rider" title: the Marketplace puts the notes under its own heading.
            .map { notes -> markdownToHTML(notes.lines().dropWhile { it.startsWith("# ") || it.isBlank() }.joinToString("\n")) }

        ideaVersion {
            sinceBuild = riderWave
            untilBuild = "$riderWave.*"
        }
    }

    // Verified against the one Rider the plugin is built for (`current()`: the riderSdkVersion platform the
    // build already downloaded), not a spread of releases: the plugin's range is that release alone, and a
    // second IDE download per verification costs CI time and developer disk for no coverage the range needs.
    // Every API this plugin depends on (LspServerManager, LspServerDescriptor, LspServerSupportProvider) is
    // @Experimental, so this is still the cheap, bytecode-level early warning when riderSdkVersion is bumped.
    pluginVerification {
        // The JetBrains Marketplace rejects a plugin that uses @ApiStatus.Internal API, so any such
        // usage fails the build here instead of at publish time. Spelled out rather than relying on
        // the Gradle plugin's default, which has changed between releases.
        failureLevel = listOf(
            VerifyPluginTask.FailureLevel.COMPATIBILITY_PROBLEMS,
            VerifyPluginTask.FailureLevel.INTERNAL_API_USAGES,
            VerifyPluginTask.FailureLevel.OVERRIDE_ONLY_API_USAGES,
        )

        ides {
            current()
        }
    }
}

// ── Bundle the Reqnroll.IdeSupport LSP server ───────────────────────────────
//
// ReqnrollServerPathResolver (src/main/kotlin/.../lsp/ReqnrollServerPathResolver.kt)
// expects server/<rid>/Reqnroll.IdeSupport.LSP.Server[.exe] under the plugin's own
// install directory, for whichever RID matches the OS Rider is actually running on
// — so a distributable build needs every supported RID bundled at once, mirroring
// the layout src/VSCode's build produces (a single, OS-detecting .vsix/.zip).
//
// Two ways to populate server/<rid>/ here, matching the `UseExternalLspServerBuild`
// / `LspServerBuildDir` MSBuild properties the VS extension build already uses for
// the same problem (see ci.yml's build-vs-extension job):
//
//  - Local dev (no -PlspServerBuildDir): publishServer runs `dotnet publish` for the
//    host RID only — fast, and sufficient since a local `runIde` only ever needs the
//    server for the OS it's running on.
//  - CI (-PlspServerBuildDir=<dir>): skips publishServer entirely and instead copies
//    whichever server-<rid> subdirectories already exist under <dir> — CI populates
//    those from the already-built-and-tested artifacts test-lsp.yml publishes, so
//    Gradle never needs `dotnet` on the CI runner at all.

// Project.exec was removed in Gradle 9 -- ExecOperations is the injected replacement that still
// runs eagerly and streams output to the console the way Project.exec used to (unlike
// ProviderFactory.exec, which is lazy and silent).
val execOperations = serviceOf<ExecOperations>()

val repoRoot = layout.projectDirectory.dir("../..").asFile.canonicalFile
val allServerRids = listOf("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64")

fun defaultServerRid(): String {
    val os = OperatingSystem.current()
    val arch = System.getProperty("os.arch").lowercase()
    return when {
        os.isWindows -> if (arch.contains("aarch64") || arch.contains("arm64")) "win-arm64" else "win-x64"
        os.isMacOsX -> if (arch.contains("aarch64") || arch.contains("arm")) "osx-arm64" else "osx-x64"
        else -> if (arch.contains("aarch64") || arch.contains("arm64")) "linux-arm64" else "linux-x64"
    }
}

// Override with e.g. `./gradlew runIde -PserverRid=linux-x64` to publish/bundle a
// different single RID for local dev. Ignored once -PlspServerBuildDir is set.
val serverRid = (findProperty("serverRid") as String?) ?: defaultServerRid()
val serverOutputDir = layout.projectDirectory.dir("server/$serverRid")
val serverProject = File(repoRoot, "src/LSP/Reqnroll.IdeSupport.LSP.Server/Reqnroll.IdeSupport.LSP.Server.csproj")
val connectorProject = File(repoRoot, "src/LSP/Reqnroll.IdeSupport.LSP.Connector/Connector/Connector.csproj")

// `runIde` is the local dev-sandbox entry point — Gradle itself has no MSBuild-style
// Debug/Release build-type concept, so "Debug build of the Rider plugin" is interpreted as
// "invoked via runIde" (as opposed to buildPlugin/verifyPlugin/CI, which package for real
// distribution and should keep bundling the Release server). Checked via the requested task
// names rather than a project property so plain `./gradlew runIde` does the right thing with
// no extra flags.
val isRunIdeInvocation = "runIde" in requestedTaskNames
val serverConfiguration = if (isRunIdeInvocation) "Debug" else "Release"

// Directory containing one server-<rid>-shaped subdirectory per RID, pre-published
// and tested by CI (see .github/workflows/ci.yml's build-rider-plugin job). When set,
// publishServer is skipped and prepareSandbox bundles every RID found here instead
// of just the host's.
val externalServerBuildDir = (findProperty("lspServerBuildDir") as String?)?.let { File(it) }

val publishServer by tasks.registering(Exec::class) {
    group = "reqnroll"
    description = "Publishes Reqnroll.IdeSupport.LSP.Server (RID=$serverRid, configuration=$serverConfiguration) " +
        "into server/$serverRid. Skipped when -PlspServerBuildDir is set."
    onlyIf { externalServerBuildDir == null }

    // Track the full source trees that feed the published server (not just the .csproj file
    // itself, which was the previous, too-narrow input — Gradle's up-to-date check would report
    // "up-to-date" and silently skip republishing whenever any .cs file changed without also
    // touching the .csproj, serving a stale binary to runIde just like VS Code's F5 did before
    // dev-publish-server.mjs, except less visibly since Gradle reported success). Covers both
    // src/LSP (Server + Connector + all their project references) and src/Core (Common, which
    // the Server references but isn't under src/LSP).
    inputs.files(
        fileTree(File(repoRoot, "src/LSP")) { exclude("**/bin/**", "**/obj/**") },
        fileTree(File(repoRoot, "src/Core")) { exclude("**/bin/**", "**/obj/**") },
    )
    // Also invalidate the up-to-date check when switching between runIde (Debug) and
    // buildPlugin/CI (Release) against otherwise-unchanged source, so alternating between the
    // two locally doesn't serve a stale build from the other configuration.
    inputs.property("serverConfiguration", serverConfiguration)
    outputs.dir(serverOutputDir)

    doFirst {
        // Restore the Connector project for this RID first — it's multi-TFM and doesn't
        // resolve correctly as part of the Server's own restore. Same requirement as
        // src/VSCode/scripts/publish-server.sh.
        // `execOperations.exec` (not `project.exec`, removed in Gradle 9, and not bare `exec` —
        // this task is itself an `Exec` task, which has its own no-arg `exec(): Unit` member that
        // shadows any unqualified `exec(Action)` extension).
        execOperations.exec {
            commandLine("dotnet", "restore", connectorProject.toString(), "--runtime", serverRid)
        }
    }

    commandLine(
        "dotnet", "publish", serverProject.toString(),
        "--configuration", serverConfiguration,
        "--runtime", serverRid,
        "--self-contained", "true",
        "--nologo",
        "--output", serverOutputDir.asFile.absolutePath,
    )
}

// ── Rider backend module (.feature breakpoints) ──
//
// A small .NET module that runs in Rider's ReSharper backend process and lets the debugger offer
// breakpoints in .feature files (see docs/Archive/Rider-Feature-Breakpoints-Plan.md). Unlike the Kotlin code, it is
// compiled against one Rider SDK version (`riderSdkVersion`), the same release the Kotlin code targets (see the
// top of this file). Every build bundles it; it needs the .NET SDK, and NuGet restores the JetBrains.Rider.SDK
// package. The test sandbox leaves it out: the Kotlin tests run no ReSharper backend.
//
// Pre-built by CI and passed in with -PbackendBuildDir (a directory holding the module's DLLs), in
// which case compileBackend is skipped, mirroring -PlspServerBuildDir above. The module references
// Reqnroll.IdeSupport.TestReporter.Common and compiles the TestReporter.Session shared project, so their
// sources are inputs too, and TestReporter.Common.dll ships next to the module's own DLL.
val backendDir = layout.projectDirectory.dir("dotnet")
val backendAssemblyName = "Reqnroll.IdeSupport.Rider.Backend"
val backendProject = File(backendDir.asFile, "$backendAssemblyName/$backendAssemblyName.csproj")
val backendOutputDir = layout.projectDirectory.dir("dotnet/$backendAssemblyName/bin/Release/net472")
val externalBackendBuildDir = (findProperty("backendBuildDir") as String?)?.let { File(it) }

val compileBackend by tasks.registering(Exec::class) {
    group = "reqnroll"
    description = "Builds the Rider backend module against the Rider SDK. Skipped when -PbackendBuildDir is set."
    onlyIf { externalBackendBuildDir == null }

    inputs.files(
        fileTree(backendDir) { exclude("**/bin/**", "**/obj/**") },
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.Common")) { exclude("**/bin/**", "**/obj/**") },
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.Session")),
    )
    inputs.property("riderSdkVersion", riderSdkVersion)
    outputs.dir(backendOutputDir)

    commandLine(
        "dotnet", "build", backendProject.toString(),
        "--configuration", "Release",
        "--nologo",
        "-p:RiderSdkVersion=$riderSdkVersion",
    )
}

// ── Bundle the Reqnroll.IdeSupport.TestLogger (LSP-server outcome pipeline, #700/#702) ──
//
// Unlike the server above, the logger targets netstandard2.0 with no self-contained runtime
// (it loads inside whichever dotnet test/vstest process is already running — see its own
// project file's remarks), so there is no per-RID bundling to do: one framework-dependent
// publish serves every OS. ReqnrollTestLoggerPathResolver expects
// testlogger/Reqnroll.IdeSupport.TestLogger.dll directly under the plugin's install directory.
val testLoggerOutputDir = layout.projectDirectory.dir("testlogger")
val testLoggerProject = File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestLogger/Reqnroll.IdeSupport.TestLogger.csproj")

// Mirrors -PlspServerBuildDir: ci.yml's build-rider-plugin job sets it to test-lsp.yml's
// downloaded `testlogger` artifact, so Gradle never needs `dotnet` on the CI runner building
// the Rider plugin.
val externalTestLoggerBuildDir = (findProperty("lspTestLoggerBuildDir") as String?)?.let { File(it) }

val publishTestLogger by tasks.registering(Exec::class) {
    group = "reqnroll"
    description = "Publishes Reqnroll.IdeSupport.TestLogger into testlogger/. Skipped when -PlspTestLoggerBuildDir is set."
    onlyIf { externalTestLoggerBuildDir == null }

    inputs.files(
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestLogger")) { exclude("**/bin/**", "**/obj/**") },
    )
    outputs.dir(testLoggerOutputDir)

    commandLine(
        "dotnet", "publish", testLoggerProject.toString(),
        "--configuration", serverConfiguration,
        "--nologo",
        "--output", testLoggerOutputDir.asFile.absolutePath,
    )
}

// ── Bundle the Reqnroll.IdeSupport.TestReporter.MTP (issue #715 phase 4) ──
//
// The MTP-side counterpart to the VSTest logger above. Issue #741: what ships is the reporter's
// *source bundle* — Reqnroll.IdeSupport.TestReporter.MTP.targets + ReporterSource/*.cs — written into
// mtpreporter/ by the reporter project's PublishReporterBundle target (not `dotnet publish`, which would
// also copy the reporter's assemblies, which nothing uses at run time). RunTestRunner writes each MTP project's
// project-local obj/<Project>.csproj.reqnroll-ide.targets stub (MtpProjectStubs) importing that
// .targets file, which compiles the sources into the user's own test assembly;
// ReqnrollMtpReporterPathResolver expects mtpreporter/Reqnroll.IdeSupport.TestReporter.MTP.targets and
// mtpreporter/ReporterSource/ directly under the plugin's install directory.
val mtpReporterOutputDir = layout.projectDirectory.dir("mtpreporter")
val mtpReporterProject = File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.MTP/Reqnroll.IdeSupport.TestReporter.MTP.csproj")

// Mirrors -PlspTestLoggerBuildDir above.
val externalMtpReporterBuildDir = (findProperty("lspMtpReporterBuildDir") as String?)?.let { File(it) }

val publishMtpReporter by tasks.registering(Exec::class) {
    group = "reqnroll"
    description = "Writes the Reqnroll.IdeSupport.TestReporter.MTP source bundle into mtpreporter/. Skipped when -PlspMtpReporterBuildDir is set."
    onlyIf { externalMtpReporterBuildDir == null }

    inputs.files(
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.MTP")) { exclude("**/bin/**", "**/obj/**") },
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.Common")) { exclude("**/bin/**", "**/obj/**") },
        fileTree(File(repoRoot, "src/Core/Reqnroll.IdeSupport.TestReporter.Session")),
    )
    outputs.dir(mtpReporterOutputDir)

    commandLine(
        "dotnet", "msbuild", mtpReporterProject.toString(),
        "-t:PublishReporterBundle",
        "-p:Configuration=$serverConfiguration",
        "-p:ReporterBundleDir=${mtpReporterOutputDir.asFile.absolutePath}",
        "-nologo",
    )
}

// CI hands the per-RID server over via artifact zips, which drop the Unix executable bit, and Gradle
// copies preserve whatever mode the source had -- so the extensionless server/connector apphosts would
// land in the plugin zip as 0644 and fail to spawn on Linux/macOS (issue #979). Force rwxr-xr-x on them
// (harmless on Windows, where the binaries have .exe names and never match).
fun CopySpec.makeServerBinariesExecutable() {
    filesMatching(listOf("**/Reqnroll.IdeSupport.LSP.Server", "**/reqnroll-ide-connector")) {
        permissions { unix("rwxr-xr-x") }
    }
}

// The plugin zip is re-packed from the sandbox by buildPlugin, which writes entries with default modes
// rather than the sandbox files' modes, so the executable bit has to be set on that task too.
tasks.named("buildPlugin", Zip::class) {
    makeServerBinariesExecutable()
}

// The IntelliJ Platform Gradle Plugin registers one PrepareSandboxTask per run/test entry point
// (prepareSandbox, prepareSandbox_runIde, prepareSandbox_runIdeBackend, prepareSandbox_runIdeFrontend,
// prepareTestSandbox, ...) — each populating its own separate sandbox directory. Configuring only the
// plain "prepareSandbox" task by name (the original shape here) left every other variant's sandbox
// without server/testlogger/mtpreporter: `runIde`, `runIdeBackend`, and `runIdeFrontend` each depend on
// their own *_runIde*-suffixed task, not on "prepareSandbox" — so a plugin launched via `runIde` got a
// sandbox with only the plugin jar, and the LSP server failed to start with "server not found" (no
// server/<rid>/ directory at all). withType(...).configureEach applies this to every current and future
// PrepareSandboxTask instance uniformly, regardless of which entry point registered it.
tasks.withType<PrepareSandboxTask>().configureEach {
    val externalDir = externalServerBuildDir
    if (externalDir == null) {
        dependsOn(publishServer)
        from(serverOutputDir) {
            into("${project.name}/server/$serverRid")
            makeServerBinariesExecutable()
        }
    } else {
        allServerRids.forEach { rid ->
            val ridDir = File(externalDir, rid)
            if (ridDir.exists()) {
                from(ridDir) {
                    into("${project.name}/server/$rid")
                    makeServerBinariesExecutable()
                }
            }
        }
    }

    if (!name.startsWith("prepareTest")) {
        val externalBackendDir = externalBackendBuildDir
        val backendFiles = listOf(
            "$backendAssemblyName.dll", "$backendAssemblyName.pdb",
            "Reqnroll.IdeSupport.TestReporter.Common.dll", "Reqnroll.IdeSupport.TestReporter.Common.pdb",
        )
        if (externalBackendDir == null) {
            dependsOn(compileBackend)
            from(backendOutputDir) {
                include(backendFiles)
                into("${project.name}/dotnet")
            }
        } else {
            from(externalBackendDir) {
                include(backendFiles)
                into("${project.name}/dotnet")
            }
        }
    }

    val externalLoggerDir = externalTestLoggerBuildDir
    if (externalLoggerDir == null) {
        dependsOn(publishTestLogger)
        from(testLoggerOutputDir) {
            into("${project.name}/testlogger")
        }
    } else {
        from(externalLoggerDir) {
            into("${project.name}/testlogger")
        }
    }

    // Licences of the third-party components the plugin bundles (the jars in lib/, the LSP server and
    // its .NET runtime), made by tools/ThirdPartyNotices.ps1. CI checks the built zip against it.
    from(File(repoRoot, "THIRD-PARTY-NOTICES.txt")) {
        into(project.name)
    }

    val externalMtpDir = externalMtpReporterBuildDir
    if (externalMtpDir == null) {
        dependsOn(publishMtpReporter)
        from(mtpReporterOutputDir) {
            exclude(".bundle-stamp") // PublishReporterBundle's staleness marker; not part of the bundle.
            into("${project.name}/mtpreporter")
        }
    } else {
        from(externalMtpDir) {
            into("${project.name}/mtpreporter")
        }
    }
}

tasks {
    wrapper {
        gradleVersion = "9.8.2"
    }
}

// Flags the sandboxed IDE process launched by `runIde` as a dev sandbox so
// ReqnrollLspServerDescriptor can default to verbose LSP server logging there, without
// affecting a real installed plugin (which never sets this system property). runIde is a
// JavaExec-derived task in the IntelliJ Platform Gradle Plugin, so `systemProperty` applies to
// the JVM it launches (the sandboxed IDE itself, not our LSP server subprocess — the plugin
// code reads it and passes the corresponding --log-level through when it spawns the server).
tasks.matching { it.name == "runIde" }.configureEach {
    (this as? JavaExec)?.systemProperty("reqnroll.devSandbox", "true")
}

// ── Built-in Application Insights resource (issue #1160) ──
//
// Which resource this build reports to is fixed at build time: `prod` for release builds, `dev`
// (the default) for everything else. Select with -PtelemetryEnv=prod or REQNROLL_TELEMETRY_ENV=prod
// (the same variable the VS and VS Code builds read). The per-environment keys live in
// TelemetryConnections.kt; this task only generates TelemetryBuildConfig.ENVIRONMENT and refuses a
// prod build while a PROD value is still a TODO placeholder.
val telemetryEnv = (findProperty("telemetryEnv") as String? ?: System.getenv("REQNROLL_TELEMETRY_ENV"))
    ?.trim()?.lowercase()?.ifEmpty { null } ?: "dev"
require(telemetryEnv == "dev" || telemetryEnv == "prod") { "telemetryEnv must be 'dev' or 'prod' (was '$telemetryEnv')" }

val telemetryConnectionsFile = layout.projectDirectory.file("src/main/kotlin/net/reqnroll/idesupport/rider/telemetry/TelemetryConnections.kt")
val generatedTelemetryDir = layout.buildDirectory.dir("generated/telemetry/kotlin")

val generateTelemetryBuildConfig by tasks.registering {
    group = "reqnroll"
    description = "Generates TelemetryBuildConfig (dev/prod Application Insights selection, issue #1160)."
    inputs.property("telemetryEnv", telemetryEnv)
    inputs.file(telemetryConnectionsFile)
    outputs.dir(generatedTelemetryDir)

    doLast {
        if (telemetryEnv == "prod") {
            val placeholder = telemetryConnectionsFile.asFile.readLines()
                .any { it.contains("const val PROD_") && it.contains("TODO") }
            check(!placeholder) {
                "TelemetryConnections.kt: a PROD_ value is still a TODO placeholder; paste the real " +
                    "Application Insights values before a prod build."
            }
        }
        val dir = generatedTelemetryDir.get().asFile.resolve("net/reqnroll/idesupport/rider/telemetry")
        dir.mkdirs()
        dir.resolve("TelemetryBuildConfig.kt").writeText(
            """
            package net.reqnroll.idesupport.rider.telemetry

            // Generated by the generateTelemetryBuildConfig Gradle task. Do not edit; not committed.
            internal object TelemetryBuildConfig {
                const val ENVIRONMENT = "$telemetryEnv"
            }
            """.trimIndent() + "\n",
        )
    }
}

kotlin.sourceSets.named("main") {
    kotlin.srcDir(generateTelemetryBuildConfig)
}
