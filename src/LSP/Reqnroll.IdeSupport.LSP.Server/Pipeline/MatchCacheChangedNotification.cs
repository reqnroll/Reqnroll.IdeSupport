using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Effect: an open feature document at <see cref="Uri"/> was re-parsed, and its tags and binding matches
/// in <see cref="Core.Matching.IBindingMatchService"/> were replaced.
/// </summary>
/// <remarks>
/// <para>
/// Published only by <see cref="Parsing.FeatureDocumentReparser"/>, the owner of that derived state. It
/// re-parses for <see cref="Features.TextSync.TextDocumentSyncHandler"/> (text edits),
/// <see cref="Features.DocumentActivated.DocumentActivatedHandler"/> (document activation) and
/// <see cref="ProjectFeatureFileReconciler"/> (binding-registry, membership and project configuration
/// changes).
/// </para>
/// <para>
/// Consumers re-read the current tags and match set rather than receiving them:
/// <see cref="DiagnosticsPublishHandler"/> pushes <c>textDocument/publishDiagnostics</c>;
/// <see cref="SemanticTokensPushHandler"/> pushes semantic tokens (Visual Studio only);
/// <see cref="SemanticTokensRefreshHandler"/>, <see cref="InlayHintRefreshHandler"/> and
/// <see cref="CodeLensRefreshHandler"/> ask the client to refresh semantic tokens, inlay hints and
/// step-usage code lenses.
/// </para>
/// <para>
/// <b>Consumers must be idempotent:</b> handling the same notification twice must leave the same
/// observable end state as handling it once. Every current handler re-reads current state and pushes a
/// full result or a refresh request rather than an incremental delta. A new handler must keep it so.
/// </para>
/// <para>
/// A closed file whose matches were rewritten raises <see cref="ClosedFileMatchCacheChangedNotification"/>
/// instead.
/// </para>
/// </remarks>
public record MatchCacheChangedNotification(
    DocumentUri Uri,
    int Version) : INotification;
