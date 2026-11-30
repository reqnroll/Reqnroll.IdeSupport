package net.reqnroll.idesupport.rider.actions

import org.eclipse.lsp4j.Position
import org.eclipse.lsp4j.Range
import org.eclipse.lsp4j.RenameFile
import org.eclipse.lsp4j.SnippetTextEdit
import org.eclipse.lsp4j.StringValue
import org.eclipse.lsp4j.TextDocumentEdit
import org.eclipse.lsp4j.TextEdit
import org.eclipse.lsp4j.VersionedTextDocumentIdentifier
import org.eclipse.lsp4j.WorkspaceEdit
import org.eclipse.lsp4j.jsonrpc.messages.Either
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class RenameWorkspaceEditApplierTest {
    private fun textEdit(line: Int, char: Int, newText: String) =
        TextEdit(Range(Position(line, char), Position(line, char)), newText)

    @Test
    fun `editsByUri groups documentChanges edits per uri`() {
        val featureEdit = TextDocumentEdit(
            VersionedTextDocumentIdentifier("file:///repo/Calculator.feature", null),
            listOf(Either.forLeft(textEdit(3, 4, "the sum is {int}"))),
        )
        val csEdit = TextDocumentEdit(
            VersionedTextDocumentIdentifier("file:///repo/CalculatorSteps.cs", null),
            listOf(Either.forLeft(textEdit(10, 8, "the sum is {int}"))),
        )
        val edit = WorkspaceEdit(
            listOf(Either.forLeft(featureEdit), Either.forLeft(csEdit)),
        )

        val result = RenameWorkspaceEditApplier.editsByUri(edit)

        assertEquals(setOf("file:///repo/Calculator.feature", "file:///repo/CalculatorSteps.cs"), result.keys)
        assertEquals(1, result["file:///repo/Calculator.feature"]!!.size)
        assertEquals(1, result["file:///repo/CalculatorSteps.cs"]!!.size)
    }

    @Test
    fun `editsByUri flattens multiple documentChanges entries for the same uri`() {
        val uri = "file:///repo/Calculator.feature"
        val first = TextDocumentEdit(VersionedTextDocumentIdentifier(uri, null), listOf(Either.forLeft(textEdit(1, 0, "a"))))
        val second = TextDocumentEdit(VersionedTextDocumentIdentifier(uri, null), listOf(Either.forLeft(textEdit(5, 0, "b"))))
        val edit = WorkspaceEdit(listOf(Either.forLeft(first), Either.forLeft(second)))

        val result = RenameWorkspaceEditApplier.editsByUri(edit)

        assertEquals(2, result[uri]!!.size)
    }

    @Test
    fun `editsByUri drops snippet edits and keeps plain text edits`() {
        val uri = "file:///repo/Calculator.feature"
        val snippet = SnippetTextEdit(Range(Position(2, 0), Position(2, 0)), StringValue().apply { kind = "snippet"; value = "\${1:x}" })
        val documentEdit = TextDocumentEdit(
            VersionedTextDocumentIdentifier(uri, null),
            listOf(Either.forLeft(textEdit(1, 0, "a")), Either.forRight(snippet)),
        )

        val result = RenameWorkspaceEditApplier.editsByUri(WorkspaceEdit(listOf(Either.forLeft(documentEdit))))

        assertEquals(listOf("a"), result[uri]!!.map { it.newText })
    }

    @Test
    fun `editsByUri falls back to the legacy changes map when documentChanges is absent`() {
        val edit = WorkspaceEdit(
            mapOf("file:///repo/Calculator.feature" to listOf(textEdit(3, 4, "the sum is {int}"))),
        )

        val result = RenameWorkspaceEditApplier.editsByUri(edit)

        assertEquals(setOf("file:///repo/Calculator.feature"), result.keys)
        assertEquals(1, result["file:///repo/Calculator.feature"]!!.size)
    }

    @Test
    fun `editsByUri drops ResourceOperation entries and keeps TextDocumentEdit entries`() {
        val featureEdit = TextDocumentEdit(
            VersionedTextDocumentIdentifier("file:///repo/Calculator.feature", null),
            listOf(Either.forLeft(textEdit(3, 4, "the sum is {int}"))),
        )
        val renameOperation = RenameFile().apply {
            oldUri = "file:///repo/Old.feature"
            newUri = "file:///repo/New.feature"
        }
        val edit = WorkspaceEdit(
            listOf(Either.forLeft(featureEdit), Either.forRight(renameOperation)),
        )

        val result = RenameWorkspaceEditApplier.editsByUri(edit)

        assertEquals(setOf("file:///repo/Calculator.feature"), result.keys)
        assertEquals(1, result["file:///repo/Calculator.feature"]!!.size)
        assertTrue("file:///repo/Old.feature" !in result)
        assertTrue("file:///repo/New.feature" !in result)
    }

    @Test
    fun `editsByUri returns emptyMap when both documentChanges and changes are null`() {
        val edit = WorkspaceEdit()

        val result = RenameWorkspaceEditApplier.editsByUri(edit)

        assertEquals(emptyMap(), result)
    }

    @Test
    fun `orderForApplication sorts edits in reverse document order`() {
        val edits = listOf(
            textEdit(1, 0, "first"),
            textEdit(10, 2, "third"),
            textEdit(10, 0, "second"),
        )

        val ordered = RenameWorkspaceEditApplier.orderForApplication(edits)

        assertEquals(listOf("third", "second", "first"), ordered.map { it.newText })
    }

    @Test
    fun `applyGuarded returns false and skips the write when a target is read-only`() {
        var writeRan = false

        val applied = RenameWorkspaceEditApplier.applyGuarded(
            ensureWritable = { false },
            write = { writeRan = true; true },
        )

        assertFalse(applied)
        assertFalse(writeRan, "no document may be mutated once the read-only check fails")
    }

    @Test
    fun `applyGuarded returns true when the targets are writable and the write succeeds`() {
        var writeRan = false

        val applied = RenameWorkspaceEditApplier.applyGuarded(
            ensureWritable = { true },
            write = { writeRan = true; true },
        )

        assertTrue(applied)
        assertTrue(writeRan)
    }

    @Test
    fun `applyGuarded returns false when the write throws mid-apply`() {
        val applied = RenameWorkspaceEditApplier.applyGuarded(
            ensureWritable = { true },
            write = { throw IllegalStateException("offset out of range") },
        )

        assertFalse(applied)
    }

    @Test
    fun `applyEditsByUri returns false for an empty edit set`() {
        val ok = RenameWorkspaceEditApplier.applyEditsByUri<String>(emptyMap(), { null }, { _, _ -> })

        assertFalse(ok, "an edit that reaches no file must not be reported as applied (#989)")
    }

    @Test
    fun `applyEditsByUri returns true and applies every edit when all documents resolve`() {
        val uriA = "file:///repo/Calculator.feature"
        val uriB = "file:///repo/CalculatorSteps.cs"
        val byUri = mapOf(uriA to listOf(textEdit(3, 4, "a")), uriB to listOf(textEdit(9, 1, "b")))
        val applied = mutableListOf<String>()

        val ok = RenameWorkspaceEditApplier.applyEditsByUri(byUri, { it }, { doc, _ -> applied += doc })

        assertTrue(ok)
        assertEquals(setOf(uriA, uriB), applied.toSet())
    }

    @Test
    fun `applyEditsByUri returns false when a document cannot be resolved`() {
        val uriA = "file:///repo/Calculator.feature"
        val uriB = "file:///repo/Vanished.feature"
        val byUri = mapOf(uriA to listOf(textEdit(3, 4, "a")), uriB to listOf(textEdit(1, 0, "b")))
        val applied = mutableListOf<String>()

        val ok = RenameWorkspaceEditApplier.applyEditsByUri(
            byUri,
            { uri -> uri.takeUnless { it.contains("Vanished") } },
            { doc, _ -> applied += doc },
        )

        assertFalse(ok, "a skipped edit must make the whole apply report not-applied (#989)")
        assertEquals(setOf(uriA), applied.toSet())
    }
}
