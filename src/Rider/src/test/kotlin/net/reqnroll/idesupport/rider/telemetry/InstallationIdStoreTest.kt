package net.reqnroll.idesupport.rider.telemetry

import java.io.File
import java.util.UUID
import kotlin.io.path.createTempDirectory
import kotlin.test.AfterTest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

class InstallationIdStoreTest {
    private val tempDir: File = createTempDirectory("reqnroll-installation-id").toFile()

    @AfterTest
    fun cleanUp() {
        tempDir.deleteRecursively()
    }

    @Test
    fun `creates and persists a new id when the file does not exist`() {
        val file = File(tempDir, "Reqnroll/rider-installationid")

        val id = InstallationIdStore(file).get()

        assertNotNull(InstallationIdStore.parseUuid(id))
        assertEquals(id, file.readText())
    }

    @Test
    fun `reads the persisted id, normalising surrounding whitespace`() {
        val existing = "491ed5c0-9f25-4c27-941a-19b17cc81c87"
        val file = File(tempDir, "rider-installationid").apply { writeText("  $existing\n") }

        assertEquals(existing, InstallationIdStore(file).get())
    }

    @Test
    fun `replaces a file that does not hold a GUID`() {
        val file = File(tempDir, "rider-installationid").apply { writeText("not-a-guid") }

        val id = InstallationIdStore(file).get()

        assertNotNull(InstallationIdStore.parseUuid(id))
        assertEquals(id, file.readText())
    }

    @Test
    fun `returns the same id on repeated calls and from a second store`() {
        val file = File(tempDir, "rider-installationid")

        val first = InstallationIdStore(file).get()

        assertEquals(first, InstallationIdStore(file).get())
    }

    @Test
    fun `falls back to a stable in-memory id when the file cannot be written`() {
        // A directory where the file should be makes both reading and writing fail.
        val file = File(tempDir, "rider-installationid").apply { mkdirs() }
        val store = InstallationIdStore(file)

        val first = store.get()

        assertNotNull(InstallationIdStore.parseUuid(first))
        assertEquals(first, store.get())
        assertTrue(file.isDirectory)
    }

    @Test
    fun `does not create anything until the id is asked for`() {
        val file = File(tempDir, "Reqnroll/rider-installationid")

        InstallationIdStore(file)

        assertFalse(file.exists())
    }

    @Test
    fun `works without a file`() {
        val store = InstallationIdStore(null)

        assertEquals(store.get(), store.get())
    }

    @Test
    fun `default file is in the local Reqnroll application directory on Windows`() {
        assertEquals(
            File("C:\\Users\\me\\AppData\\Local", "Reqnroll/rider-installationid"),
            InstallationIdStore.defaultFile("Windows 11", "C:\\Users\\me\\AppData\\Local", "C:\\Users\\me"),
        )
    }

    @Test
    fun `default file follows the shared application directory on macOS and Linux`() {
        assertEquals(
            File("/Users/me", "Library/Logs/Reqnroll/rider-installationid"),
            InstallationIdStore.defaultFile("Mac OS X", null, "/Users/me"),
        )
        assertEquals(
            File("/home/me", ".local/share/Reqnroll/rider-installationid"),
            InstallationIdStore.defaultFile("Linux", null, "/home/me"),
        )
    }

    @Test
    fun `parseUuid rejects text that is not a GUID`() {
        assertNull(InstallationIdStore.parseUuid(""))
        assertNull(InstallationIdStore.parseUuid("hello"))
        assertEquals(UUID(1, 2).toString(), InstallationIdStore.parseUuid(UUID(1, 2).toString().uppercase()))
    }
}
