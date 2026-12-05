using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.LSP.Core.Ide;
using Reqnroll.IdeSupport.LSP.Server.Protocol;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Protocol;

public class ClientEditEncodingTests
{
    private static readonly IdeBehaviours CaretMarkerClient = new() { TreatsDollarZeroInEditTextAsCaretMarker = true };

    private static readonly DocumentUri FeatureUri = DocumentUri.From("file:///c:/project/Price.feature");
    private static readonly DocumentUri StepsUri   = DocumentUri.From("file:///c:/project/Steps.cs");

    private const string WithMarker    = "the price must be $0.0";
    private const string WithMarkerOut = "$0the price must be \\$0.0";
    private const string NoMarker      = "the price must be $180.0";

    private static TextEdit Edit(string newText, int line = 0) =>
        new() { Range = new LspRange(new Position(line, 0), new Position(line, 5)), NewText = newText };

    [Fact]
    public void A_text_edit_with_a_caret_marker_is_encoded_and_keeps_its_range()
    {
        var edit = Edit(WithMarker, line: 3);

        var encoded = ClientEditEncoding.Encode(edit, CaretMarkerClient);

        encoded.NewText.Should().Be(WithMarkerOut);
        encoded.Range.Should().Be(edit.Range);
    }

    [Fact]
    public void A_text_edit_without_a_caret_marker_is_returned_as_it_is()
    {
        var edit = Edit(NoMarker);

        ClientEditEncoding.Encode(edit, CaretMarkerClient).Should().BeSameAs(edit);
    }

    [Fact]
    public void An_annotated_edit_stays_annotated()
    {
        var edit = new AnnotatedTextEdit { Range = Edit("").Range, NewText = WithMarker, AnnotationId = "feature" };

        var encoded = ClientEditEncoding.Encode(edit, CaretMarkerClient);

        encoded.Should().BeOfType<AnnotatedTextEdit>()
            .Which.AnnotationId.Identifier.Should().Be("feature");
        encoded.NewText.Should().Be(WithMarkerOut);
    }

    [Fact]
    public void A_client_that_applies_edits_literally_gets_every_shape_unchanged()
    {
        var edit = new WorkspaceEdit { Changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>> { [FeatureUri] = [Edit(WithMarker)] } };
        var container = new TextEditContainer(Edit(WithMarker));
        var action = new CommandOrCodeAction(new CodeAction { Title = "Define", Edit = edit });

        ClientEditEncoding.Encode(edit, IdeBehaviours.None).Should().BeSameAs(edit);
        ClientEditEncoding.Encode(container, IdeBehaviours.None).Should().BeSameAs(container);
        ClientEditEncoding.Encode(action, IdeBehaviours.None).Should().BeSameAs(action);
    }

    [Fact]
    public void The_changes_map_is_encoded_per_edit()
    {
        var edit = new WorkspaceEdit
        {
            Changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>>
            {
                [FeatureUri] = [Edit(WithMarker, 2), Edit(NoMarker, 3)],
                [StepsUri]   = [Edit("\"the price must be ${float}\"", 6)],
            }
        };

        var encoded = ClientEditEncoding.Encode(edit, CaretMarkerClient)!;

        encoded.Changes![FeatureUri].Select(e => e.NewText).Should().Equal(WithMarkerOut, NoMarker);
        encoded.Changes[StepsUri].Single().NewText.Should().Be("\"the price must be ${float}\"");
    }

    [Fact]
    public void Document_changes_are_encoded_and_file_operations_and_versions_are_kept()
    {
        var edit = new WorkspaceEdit
        {
            DocumentChanges = new Container<WorkspaceEditDocumentChange>(
                new WorkspaceEditDocumentChange(new CreateFile { Uri = StepsUri }),
                new WorkspaceEditDocumentChange(new TextDocumentEdit
                {
                    TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = FeatureUri, Version = 7 },
                    Edits = new TextEditContainer(Edit(WithMarker))
                }))
        };

        var changes = ClientEditEncoding.Encode(edit, CaretMarkerClient)!.DocumentChanges!.ToList();

        changes[0].IsCreateFile.Should().BeTrue();
        changes[0].CreateFile!.Uri.Should().Be(StepsUri);
        changes[1].TextDocumentEdit!.TextDocument.Version.Should().Be(7);
        changes[1].TextDocumentEdit!.Edits.Single().NewText.Should().Be(WithMarkerOut);
    }

    [Fact]
    public void A_text_edit_container_is_encoded_per_edit()
    {
        var encoded = ClientEditEncoding.Encode(new TextEditContainer(Edit(WithMarker), Edit(NoMarker)), CaretMarkerClient)!;

        encoded.Select(e => e.NewText).Should().Equal(WithMarkerOut, NoMarker);
    }

    [Fact]
    public void A_code_action_edit_is_encoded_and_a_command_is_left_alone()
    {
        var codeAction = new CommandOrCodeAction(new CodeAction
        {
            Title = "Define step",
            IsPreferred = true,
            Edit = new WorkspaceEdit { Changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>> { [StepsUri] = [Edit(WithMarker)] } }
        });
        var command = new CommandOrCodeAction(new Command { Name = "reqnroll.copy", Title = "Copy $0" });

        var encoded = ClientEditEncoding.Encode(codeAction, CaretMarkerClient);

        encoded.CodeAction!.Title.Should().Be("Define step");
        encoded.CodeAction.IsPreferred.Should().BeTrue();
        encoded.CodeAction.Edit!.Changes![StepsUri].Single().NewText.Should().Be(WithMarkerOut);
        ClientEditEncoding.Encode(command, CaretMarkerClient).Should().BeSameAs(command);
    }
}
