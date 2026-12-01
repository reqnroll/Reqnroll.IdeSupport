package net.reqnroll.idesupport.rider.telemetry

import net.reqnroll.idesupport.rider.logging.ReqnrollDebugLogger
import java.io.File
import java.util.UUID

/**
 * Persists the anonymous telemetry installation id (sent as `ai.user.id`): a random GUID generated on
 * first use and kept in `rider-installationid` under the Reqnroll application directory
 * (`%LOCALAPPDATA%\Reqnroll` on Windows). The Rider counterpart of Visual Studio's
 * `FileInstallationIdStore`, with its own file so each IDE keeps a separate id.
 *
 * The file is deliberately outside Rider's own config directory. On Windows that directory is under
 * `%APPDATA%`, the roaming profile, so anything stored there (including the application-level
 * `PropertiesComponent`) can follow the user to other machines; it is also versioned per Rider release.
 *
 * [get] must never throw: an unreadable or unwritable file falls back to an in-memory id for the rest
 * of the session. Callers must only call it once telemetry is known to be permitted, because the first
 * call creates the file.
 */
internal class InstallationIdStore(private val file: File?) {
    private val id: String by lazy { readOrCreate() }

    /** Returns the persisted installation id, creating and persisting one if none exists yet. */
    fun get(): String = id

    private fun readOrCreate(): String {
        return try {
            file?.takeIf { it.isFile }?.readText()?.let(::parseUuid)
                ?: UUID.randomUUID().toString().also { newId ->
                    file?.let {
                        it.parentFile?.mkdirs()
                        it.writeText(newId)
                    }
                }
        } catch (ex: Exception) {
            // A read-only, locked or otherwise unusable profile must never break the plugin.
            ReqnrollDebugLogger.verbose("InstallationIdStore: could not read or persist the installation id; using an in-memory id", ex)
            UUID.randomUUID().toString()
        }
    }

    companion object {
        internal const val FILE_NAME = "rider-installationid"

        /** The store for this machine, in the shared Reqnroll application directory. */
        val default: InstallationIdStore by lazy {
            InstallationIdStore(
                defaultFile(System.getProperty("os.name"), System.getenv("LOCALAPPDATA"), System.getProperty("user.home")),
            )
        }

        /** Pure path resolution, so every OS branch is testable without touching the real environment. */
        internal fun defaultFile(osName: String, localAppData: String?, home: String): File =
            File(ReqnrollDebugLogger.applicationDirectory(osName, localAppData, home), FILE_NAME)

        /** The canonical form of [text] when it is a UUID (surrounding whitespace allowed), else `null`. */
        internal fun parseUuid(text: String): String? =
            try {
                UUID.fromString(text.trim()).toString()
            } catch (_: IllegalArgumentException) {
                null
            }
    }
}
