using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.LSP.Core.Ide;

namespace Reqnroll.IdeSupport.LSP.Server.Protocol;

/// <summary>
/// Encodes the new text of the edits the server sends so that the client applies them unchanged
/// (see <see cref="EditTextEncoder"/> and <see cref="IdeBehaviours.TreatsDollarZeroInEditTextAsCaretMarker"/>).
/// </summary>
/// <remarks>
/// Apply it where an edit leaves the server for the client's own LSP client to apply, and nowhere
/// else: an edit the server also applies to its own copy of a document, or one that the client's
/// extension applies itself (Visual Studio's Format Document and Format Selection), must keep its
/// plain text. For a client that applies edit text literally every method returns its argument,
/// the same instance.
/// </remarks>
internal static class ClientEditEncoding
{
    /// <summary>Encodes the text of every text edit in <paramref name="edit"/>.</summary>
    public static WorkspaceEdit? Encode(WorkspaceEdit? edit, IdeBehaviours behaviours)
    {
        if (edit is null || !behaviours.TreatsDollarZeroInEditTextAsCaretMarker)
            return edit;

        var changes = edit.Changes?.ToDictionary(
            kvp => kvp.Key,
            kvp => (IEnumerable<TextEdit>)kvp.Value.Select(e => Encode(e, behaviours)).ToList());

        var documentChanges = edit.DocumentChanges is null
            ? null
            : new Container<WorkspaceEditDocumentChange>(edit.DocumentChanges.Select(change => Encode(change, behaviours)));

        return edit with { Changes = changes, DocumentChanges = documentChanges };
    }

    /// <summary>Encodes the text of every edit in <paramref name="edits"/>.</summary>
    public static TextEditContainer? Encode(TextEditContainer? edits, IdeBehaviours behaviours)
    {
        if (edits is null || !behaviours.TreatsDollarZeroInEditTextAsCaretMarker)
            return edits;

        return new TextEditContainer(edits.Select(e => Encode(e, behaviours)));
    }

    /// <summary>Encodes the text of the edit a code action carries; a command is returned as it is.</summary>
    public static CommandOrCodeAction Encode(CommandOrCodeAction action, IdeBehaviours behaviours)
    {
        if (!behaviours.TreatsDollarZeroInEditTextAsCaretMarker || action.CodeAction is not { Edit: { } edit } codeAction)
            return action;

        return new CommandOrCodeAction(codeAction with { Edit = Encode(edit, behaviours) });
    }

    /// <summary>Encodes the new text of <paramref name="edit"/>, keeping its type (an annotated edit stays annotated).</summary>
    public static TextEdit Encode(TextEdit edit, IdeBehaviours behaviours)
    {
        var newText = EditTextEncoder.Encode(edit.NewText, behaviours);
        return newText == edit.NewText ? edit : edit with { NewText = newText };
    }

    private static WorkspaceEditDocumentChange Encode(WorkspaceEditDocumentChange change, IdeBehaviours behaviours)
    {
        if (!change.IsTextDocumentEdit || change.TextDocumentEdit is not { } textDocumentEdit)
            return change;

        return new WorkspaceEditDocumentChange(
            textDocumentEdit with { Edits = Encode(textDocumentEdit.Edits, behaviours)! });
    }
}
