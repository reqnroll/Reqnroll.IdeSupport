#nullable enable

namespace Reqnroll.IdeSupport.LSP.Core.Ide;

/// <summary>
/// Encodes the new text of an edit so that a client with
/// <see cref="IdeBehaviours.TreatsDollarZeroInEditTextAsCaretMarker"/> applies it unchanged.
/// </summary>
/// <remarks>
/// <para>
/// Visual Studio's LSP client (<c>WorkspaceEditBroker.ApplyTextEditsToBuffer</c>) looks for
/// <c>$0</c> not preceded by <c>\</c> in every edit it applies. When it finds one, it removes all of
/// them as caret markers and then replaces every <c>\$</c> with <c>$</c>. When it finds none, it
/// applies the text as it is, so escaping <c>$0</c> as <c>\$0</c> alone would leave the backslash in
/// the document.
/// </para>
/// <para>
/// The encoding therefore escapes every <c>$</c> as <c>\$</c> and puts one <c>$0</c> in front. The
/// client removes that <c>$0</c> (at the start of the text nothing can escape it) and turns each
/// <c>\$</c> back into <c>$</c>, which gives back the original text. A <c>\</c> that was already in
/// front of a <c>$</c> also comes back, because the escape adds a second <c>\</c> after it and the
/// client's replacement only consumes that second one. Text without a bare <c>$0</c> is left alone,
/// so the usual edit is sent exactly as built.
/// </para>
/// </remarks>
public static class EditTextEncoder
{
    private const string CaretMarker = "$0";

    /// <summary>
    /// Returns <paramref name="newText"/> encoded for a client with the given behaviours, or
    /// unchanged when the client applies edit text literally or the text has no bare <c>$0</c>.
    /// </summary>
    public static string Encode(string newText, IdeBehaviours behaviours)
    {
        if (behaviours == null || !behaviours.TreatsDollarZeroInEditTextAsCaretMarker)
            return newText;

        return EncodeForCaretMarkerClient(newText);
    }

    /// <summary>
    /// Returns <paramref name="newText"/> encoded so that a client that treats a bare <c>$0</c> as a
    /// caret marker applies it unchanged; text with no bare <c>$0</c> is returned as it is.
    /// </summary>
    public static string EncodeForCaretMarkerClient(string newText)
    {
        if (string.IsNullOrEmpty(newText) || !ContainsBareCaretMarker(newText))
            return newText;

        return CaretMarker + newText.Replace("$", "\\$");
    }

    /// <summary>
    /// Whether <paramref name="text"/> has a <c>$0</c> that is not preceded by <c>\</c>, by the same
    /// test the client uses.
    /// </summary>
    internal static bool ContainsBareCaretMarker(string text)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == '$' && text[i + 1] == '0' && (i == 0 || text[i - 1] != '\\'))
                return true;
        }
        return false;
    }
}
