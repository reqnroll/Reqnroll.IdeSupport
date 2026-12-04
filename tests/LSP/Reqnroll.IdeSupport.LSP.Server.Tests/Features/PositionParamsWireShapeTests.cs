using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Serialization;
using Reqnroll.IdeSupport.LSP.Server.Features.Definition;
using Reqnroll.IdeSupport.LSP.Server.Features.Rename;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Features;

/// <summary>
/// <see cref="FindHooksParams"/> and <see cref="RenameTargetsParams"/> declare the members of
/// <see cref="TextDocumentPositionParams"/> themselves instead of deriving from it. Every client sends
/// them in the standard position shape, so they must read and write exactly that shape.
/// </summary>
public class PositionParamsWireShapeTests
{
    private const string Uri = "file:///c:/proj/test.feature";

    private static readonly JObject StandardPosition =
        JObject.FromObject(
            new TextDocumentPositionParams { TextDocument = new TextDocumentIdentifier(DocumentUri.From(Uri)), Position = new Position(2, 4) },
            LspSerializer.Instance.JsonSerializer);

    [Fact]
    public void FindHooksParams_reads_and_writes_the_standard_position_shape_plus_its_flags()
    {
        var json = (JObject)StandardPosition.DeepClone();
        json["ownLevelOnly"] = true;
        json["includeUnresolved"] = true;

        var request = json.ToObject<FindHooksParams>(LspSerializer.Instance.JsonSerializer)!;

        request.TextDocument.Uri.Should().Be(DocumentUri.From(Uri));
        request.Position.Should().Be(new Position(2, 4));
        request.OwnLevelOnly.Should().BeTrue();
        request.IncludeUnresolved.Should().BeTrue();
        var written = JObject.FromObject(request, LspSerializer.Instance.JsonSerializer);
        JToken.DeepEquals(written, json).Should().BeTrue($"the written shape {written} should equal {json}");
    }

    [Fact]
    public void RenameTargetsParams_reads_and_writes_the_standard_position_shape_plus_its_flag()
    {
        var json = (JObject)StandardPosition.DeepClone();
        json["requireAttributeLine"] = true;

        var request = json.ToObject<RenameTargetsParams>(LspSerializer.Instance.JsonSerializer)!;

        request.TextDocument.Uri.Should().Be(DocumentUri.From(Uri));
        request.Position.Should().Be(new Position(2, 4));
        request.RequireAttributeLine.Should().BeTrue();
        var written = JObject.FromObject(request, LspSerializer.Instance.JsonSerializer);
        JToken.DeepEquals(written, json).Should().BeTrue($"the written shape {written} should equal {json}");
    }
}
