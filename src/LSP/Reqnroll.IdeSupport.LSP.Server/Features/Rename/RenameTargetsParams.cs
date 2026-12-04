#nullable enable

using Newtonsoft.Json;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

namespace Reqnroll.IdeSupport.LSP.Server.Features.Rename;

/// <summary>
/// Parameters for <c>reqnroll/renameTargets</c>. Extends the standard
/// <see cref="TextDocumentPositionParams"/> shape with an optional strictness flag.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RequireAttributeLine"/> is set by VS Code's F2 dispatcher, which must not steal an
/// ordinary C# rename-symbol away from a method or local identifier. Without it, the cursor being
/// anywhere on a bound method's declaration line — not just within the binding attribute itself —
/// counts as a match (see <see cref="RenameBindingResolver"/>'s method-identifier-line fallback),
/// which is the intended, deliberately loose behavior for the explicit "Reqnroll: Rename Step"
/// context-menu/palette command but hijacks F2 on the method name away from the native C# rename
/// provider. When true, only the binding's own attribute line counts.
/// </para>
/// <para>
/// Declares the position members itself rather than deriving from
/// <see cref="TextDocumentPositionParams"/>, which is a record: a settable DTO is a class here, and a
/// class cannot derive from a record. The JSON shape is the same.
/// </para>
/// </remarks>
public sealed class RenameTargetsParams
{
    /// <summary>The document the position is in.</summary>
    [JsonProperty("textDocument")]
    public TextDocumentIdentifier TextDocument { get; set; } = null!;

    /// <summary>The position inside the document.</summary>
    [JsonProperty("position")]
    public Position Position { get; set; } = null!;

    /// <summary>When <see langword="true"/>, only the binding's own attribute line counts as a match.</summary>
    [JsonProperty("requireAttributeLine")]
    public bool RequireAttributeLine { get; set; }
}
