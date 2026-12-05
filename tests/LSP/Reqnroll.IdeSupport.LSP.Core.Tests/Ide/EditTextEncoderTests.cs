#nullable enable

using System.Collections.Generic;
using System.Text;
using Reqnroll.IdeSupport.LSP.Core.Ide;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Ide;

public class EditTextEncoderTests
{
    private static readonly IdeBehaviours CaretMarkerClient = new() { TreatsDollarZeroInEditTextAsCaretMarker = true };

    [Theory]
    [InlineData("the price must be $0")]
    [InlineData("the price must be $0.0")]
    [InlineData("$0")]
    [InlineData("$0$0 and $00")]
    [InlineData(@"a \$0 and a $0")]
    [InlineData(@"\\$0 after two backslashes, then $0")]
    [InlineData(@"ends with a backslash $0\")]
    [InlineData("$0 then $<amount> and ${float}")]
    [InlineData("line one $0\r\nline two $1")]
    public void Text_with_a_bare_caret_marker_comes_back_unchanged_from_the_client(string text)
    {
        var encoded = EditTextEncoder.Encode(text, CaretMarkerClient);

        encoded.Should().NotBe(text);
        ApplyAsVisualStudioDoes(encoded).Should().Be(text);
    }

    [Theory]
    [InlineData("the price must be $180.0")]
    [InlineData("the price must be $<amount>")]
    [InlineData("the price must be ${float}")]
    [InlineData(@"an escaped \$0 only")]
    [InlineData("no dollar at all")]
    [InlineData("ends with $")]
    [InlineData("")]
    public void Text_without_a_bare_caret_marker_is_sent_as_it_is(string text)
    {
        var encoded = EditTextEncoder.Encode(text, CaretMarkerClient);

        encoded.Should().Be(text);
        ApplyAsVisualStudioDoes(encoded).Should().Be(text);
    }

    [Theory]
    [InlineData("the price must be $0")]
    [InlineData("the price must be $0.0")]
    public void A_client_that_applies_edit_text_literally_gets_the_text_unchanged(string text)
    {
        EditTextEncoder.Encode(text, IdeBehaviours.None).Should().Be(text);
    }

    [Fact]
    public void Unencoded_text_loses_its_caret_marker_in_the_client()
    {
        // The bug this encoding exists for.
        ApplyAsVisualStudioDoes("the price must be $0.0").Should().Be("the price must be .0");
    }

    /// <summary>
    /// What Visual Studio's LSP client does to the new text of an edit before it writes it into the
    /// buffer (<c>WorkspaceEditBroker.ApplyTextEditsToBuffer</c>, the same in VS 2022 17.14 and
    /// VS 2026): every <c>$0</c> not preceded by <c>\</c> is removed, and only then is every
    /// <c>\$</c> replaced with <c>$</c>.
    /// </summary>
    private static string ApplyAsVisualStudioDoes(string text)
    {
        var markers = new List<int>();
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == '$' && text[i + 1] == '0' && (i == 0 || text[i - 1] != '\\'))
                markers.Add(i);
        }

        if (markers.Count == 0)
            return text;

        var sb = new StringBuilder();
        var from = 0;
        foreach (var marker in markers)
        {
            sb.Append(text, from, marker - from);
            from = marker + 2;
        }
        sb.Append(text, from, text.Length - from);
        return sb.ToString().Replace("\\$", "$");
    }
}
