using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Protocol;
using Reqnroll.IdeSupport.LSP.Server.Tagging;

namespace Reqnroll.IdeSupport.LSP.Server.Features.Rename;

/// <summary>
/// Owns what happens after a rename's <see cref="WorkspaceEditBuilder"/> is built: staging the
/// server-side cache updates the edit implies, pushing the edit to Visual Studio (which needs a
/// genuine <c>workspace/applyEdit</c> push, unlike other clients), and committing — or
/// discarding — the staged updates once the client says whether it actually applied the edit.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is committed until the client confirms.</b> Running the cache updates inline at the
/// end of <see cref="RenameHandler.HandleRenameAsync"/> would rest on the optimistic assumption that
/// the client applies the edit it was handed. That fails: Rider's own pre-apply staleness check can
/// discard the edit *after* the rename response has been sent, leaving the registry describing a
/// step expression that exists in no file — "0 step usages" plus unbound-step diagnostics that survive a rebuild and a
/// close/reopen. Staging and waiting for <c>reqnroll/renameApplied</c> makes the server's view
/// derive from what the client actually did rather than from what it was asked to do.
/// </para>
/// <para>
/// <b>The Visual Studio push happens after the rename response, not inside it.</b> See
/// <see cref="SchedulePostResponseApply"/>.
/// </para>
/// </remarks>
internal sealed class RenamePostApplyCoordinator
{
    /// <summary>The server-side cache work a single rename implies, held until the client confirms.</summary>
    /// <param name="ClosedFeatureTexts">
    /// The post-rename text of each feature file that was closed when the rename was staged, keyed by
    /// <c>DocumentUri.ToString()</c>. Missing for a file whose text could not be read or whose edits
    /// did not fit it; that file is only invalidated.
    /// </param>
    private sealed record PendingCommit(
        WorkspaceEditBuilder                Builder,
        DocumentUri?                        CsFileUri,
        string?                             NewCsText,
        IReadOnlyDictionary<string, string> ClosedFeatureTexts);

    private readonly ILanguageServerFacade          _languageServer;
    private readonly ClientIdeContext               _clientIdeContext;
    private readonly IBindingMatchService           _matchService;
    private readonly IDocumentBufferService         _documentBuffer;
    private readonly ICSharpBindingDiscoveryService _csharpDiscoveryService;
    private readonly ICSharpFileTextCache           _csharpFileTextCache;
    private readonly IIdeSupportLogger              _logger;
    private readonly IDocumentGenerations           _documentGenerations;
    private readonly IGherkinDocumentTaggerService  _taggerService;
    private readonly IFileSystemForIDE              _fileSystem;
    private readonly IOperationDurationRecorder     _recorder;

    // Keyed by the rename request's own document URI (DocumentUri.ToString(), matching how every
    // other URI-keyed table in this codebase derives its key — see SelectRenameTargetParams's
    // remarks for the bug that convention exists to prevent). A rename is user-driven and rare,
    // so at most one entry per file is ever outstanding; a second rename on the same file simply
    // supersedes the first.
    private readonly ConcurrentDictionary<string, PendingCommit> _pendingCommits = new();

    public RenamePostApplyCoordinator(
        ILanguageServerFacade          languageServer,
        ClientIdeContext               clientIdeContext,
        IBindingMatchService           matchService,
        IDocumentBufferService         documentBuffer,
        ICSharpBindingDiscoveryService csharpDiscoveryService,
        ICSharpFileTextCache           csharpFileTextCache,
        IIdeSupportLogger              logger,
        IDocumentGenerations           documentGenerations,
        IGherkinDocumentTaggerService  taggerService,
        IFileSystemForIDE              fileSystem,
        IOperationDurationRecorder?    recorder = null)
    {
        _recorder                = recorder ?? NullOperationDurationRecorder.Instance;
        _languageServer          = languageServer;
        _clientIdeContext        = clientIdeContext;
        _matchService            = matchService;
        _documentBuffer          = documentBuffer;
        _csharpDiscoveryService  = csharpDiscoveryService;
        _csharpFileTextCache     = csharpFileTextCache;
        _logger                  = logger;
        _documentGenerations     = documentGenerations;
        _taggerService           = taggerService;
        _fileSystem              = fileSystem;
    }

    /// <summary>
    /// Records the cache work <paramref name="builder"/>'s edit implies, to be applied only once
    /// the client confirms it applied the edit (via <c>reqnroll/renameApplied</c>, or via Visual
    /// Studio's <c>workspace/applyEdit</c> response — see <see cref="SchedulePostResponseApply"/>).
    /// </summary>
    public void StagePendingCommit(
        DocumentUri          renameUri,
        WorkspaceEditBuilder builder,
        DocumentUri?         csFileUri,
        string?              newCsText)
    {
        _pendingCommits[renameUri.ToString()] =
            new PendingCommit(builder, csFileUri, newCsText, ComputeClosedFeatureTexts(builder));
        _logger.LogVerbose($"RenamePostApplyCoordinator: staged pending commit for '{renameUri}'");
    }

    /// <summary>
    /// Applies the staged cache updates for <paramref name="renameUri"/> when
    /// <paramref name="applied"/> is <see langword="true"/>, or drops them when the client reports
    /// it discarded the edit. A no-op when nothing is staged for that URI (a duplicate or late
    /// confirmation, or a rename that never staged anything).
    /// </summary>
    public async Task CompletePendingCommitAsync(DocumentUri renameUri, bool applied, CancellationToken cancellationToken)
    {
        if (!_pendingCommits.TryRemove(renameUri.ToString(), out var pending))
        {
            _logger.LogVerbose($"RenamePostApplyCoordinator: no pending commit staged for '{renameUri}'; ignoring confirmation (applied={applied})");
            return;
        }

        if (!applied)
        {
            _logger.LogVerbose($"RenamePostApplyCoordinator: client discarded the rename edit for '{renameUri}'; dropping staged cache updates");
            return;
        }

        // Bindings first: re-deriving the closed feature files matches their renamed steps against
        // the registry, which must already hold the renamed binding or those steps come out undefined.
        await RefreshCSharpRegistryAsync(pending.CsFileUri, pending.NewCsText, cancellationToken);
        var rewritten = await RefreshClosedFeatureFilesAsync(pending).ConfigureAwait(false);

        // The registry refresh above asks the client to refresh its step usage lenses, but it does so
        // before the closed files are re-derived from their post-rename text. Ask once more now that
        // their usages are in the cache; nothing else follows these writes.
        if (rewritten > 0)
        {
            await CodeLensRefreshRequester
                .RequestRefreshAsync(_languageServer, _clientIdeContext, _logger, projectName: string.Empty, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// For Visual Studio, pushes the edit via <c>workspace/applyEdit</c> <i>after</i> the rename
    /// response has been returned, then self-confirms the staged commit from that push's
    /// <c>Applied</c> flag. A no-op for every other client, which applies the
    /// <see cref="WorkspaceEdit"/> returned from <c>textDocument/rename</c> itself and reports back
    /// with <c>reqnroll/renameApplied</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// VS's Rename Step command sends <c>textDocument/rename</c> over a custom interception pipe
    /// that swallows this method's return value before VS's built-in LSP client ever sees it, so
    /// VS needs the edit pushed via a genuine <c>workspace/applyEdit</c> request instead — the
    /// same mechanism already proven for the Comment/Uncomment toggle (<c>CommentToggleHandler</c>).
    /// </para>
    /// <para>
    /// <b>Why this must not be awaited inside the rename handler.</b> Applying a
    /// multi-file edit makes VS <i>open</i> any touched file that was closed, which fires a
    /// <c>textDocument/didOpen</c>. OmniSharp's <c>ProcessScheduler</c> treats didOpen/didChange/
    /// didSave as <c>Serial</c> items and, on any Parallel→Serial transition, cancels <b>every</b>
    /// outstanding Parallel request with <c>ContentModified</c> — globally, with no per-document
    /// scoping. So pushing the edit from inside the request would deterministically cancel the very
    /// request that produced it: the rename applied correctly but came back to the client as
    /// <c>-32801 Content Modified</c>. Returning the response first leaves no
    /// in-flight request for that self-inflicted didOpen to cancel.
    /// </para>
    /// <para>
    /// This also keeps the handler off the shared <c>Serial</c> dispatch lane for the duration of a
    /// client round-trip. <c>textDocument/rename</c> is registered <c>Serial</c> (for
    /// multi-document snapshot consistency) and an in-flight Serial item blocks every other
    /// didOpen/didChange <i>and</i> the start of newly-arriving Parallel requests (see
    /// <c>IParseCoordinator</c>'s remarks). A push can take hundreds of milliseconds — including
    /// VS opening a closed file — which would otherwise be a whole-server stall.
    /// </para>
    /// <para>
    /// Deliberately fire-and-forget: there is no caller left to await it, since the response has
    /// already gone. A rejected push (locked/read-only file, or unsaved conflicting changes) can
    /// therefore not fail the rename request. Instead the staged cache updates are dropped, so server
    /// state still matches the files, and the user is told with a
    /// <c>reqnroll/renameNotApplied</c> notification, which the Visual Studio client shows in the
    /// same dialog it uses for a rename the server refused.
    /// </para>
    /// </remarks>
    public void SchedulePostResponseApply(DocumentUri renameUri, WorkspaceEditBuilder builder)
    {
        if (!_clientIdeContext.Behaviours.AppliesRenameResponseEditNatively)
            return;

        _ = Task.Run(() => PushAndCompleteAsync(renameUri, builder));
    }

    /// <summary>
    /// The body <see cref="SchedulePostResponseApply"/> runs off-thread: pushes the edit to Visual
    /// Studio and completes the staged commit from the result. Separated from the scheduling so
    /// tests can await it deterministically instead of polling a fire-and-forget task; production
    /// code must go through <see cref="SchedulePostResponseApply"/>, which is what keeps the rename
    /// request from awaiting a client round-trip.
    /// </summary>
    internal async Task PushAndCompleteAsync(DocumentUri renameUri, WorkspaceEditBuilder builder)
    {
        // Measured under its own label because this work runs after, and so outside, the measured
        // textDocument/rename request — the applyEdit round trip and the cache
        // commit it confirms. Without this it would simply be missing from the PERF log for VS,
        // leaving a future "rename got slow" report with nothing to look at. The other clients'
        // equivalent is measured as reqnroll/renameApplied.
        using var _perf = _recorder.Measure(InternalLspMethodNames.InternalRenamePostResponseApply, renameUri);

        // CancellationToken.None, not the request's token: by the time this runs the request has
        // completed and OmniSharp has cancelled its token, which would abort the push immediately.
        ApplyWorkspaceEditResponse? response;
        try
        {
            response = await PushEditToVisualStudioAsync(builder, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError($"RenamePostApplyCoordinator: post-response workspace/applyEdit for '{renameUri}' failed: {ex}");
            await CompletePendingCommitAsync(renameUri, applied: false, CancellationToken.None);
            ReportNotApplied(renameUri, BuildFailedMessage(ex.Message));
            return;
        }

        var applied = response is { Applied: true };
        if (!applied)
            ReportNotApplied(renameUri, BuildRejectedMessage(response?.FailureReason));

        // A failure here is the server's own cache commit, after VS has answered: the files are
        // as VS left them, so it is logged rather than reported as a rename that did not happen.
        try
        {
            await CompletePendingCommitAsync(renameUri, applied, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError($"RenamePostApplyCoordinator: committing the rename for '{renameUri}' after workspace/applyEdit (applied={applied}) failed: {ex}");
        }
    }

    /// <summary>The message shown when Visual Studio answers the push with <c>applied: false</c>.</summary>
    /// <remarks>
    /// It does not claim that no file changed: whether Visual Studio applies a multi-file edit as a
    /// whole or file by file is not known, so a rejection may follow a partial apply.
    /// </remarks>
    internal static string BuildRejectedMessage(string? failureReason)
    {
        var reason = string.IsNullOrWhiteSpace(failureReason) ? string.Empty : $" ({failureReason!.Trim()})";
        return $"The step was not renamed: Visual Studio could not apply the edit{reason}. " +
               "Check that the files it changes are not read-only or locked, then rename it again.";
    }

    /// <summary>The message shown when the push itself fails, with no answer from Visual Studio.</summary>
    internal static string BuildFailedMessage(string errorMessage)
        => $"The step was not renamed: the edit could not be sent to Visual Studio ({errorMessage}).";

    /// <summary>
    /// Tells Visual Studio the rename edit was not applied. Best effort: when the push failed because
    /// the connection is gone, this fails too, and the failure has already been logged.
    /// </summary>
    private void ReportNotApplied(DocumentUri renameUri, string message)
    {
        try
        {
            _languageServer.SendNotification(
                CustomLspMethodNames.ReqnrollRenameNotApplied,
                new RenameNotAppliedParams { Uri = renameUri, Message = message });
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"RenamePostApplyCoordinator: {CustomLspMethodNames.ReqnrollRenameNotApplied} for '{renameUri}' failed: {ex.Message}");
        }
    }

    private async Task<ApplyWorkspaceEditResponse?> PushEditToVisualStudioAsync(WorkspaceEditBuilder builder, CancellationToken cancellationToken)
    {
        // VS never advertises changeAnnotationSupport (Phase 0), so builder's edits are
        // already plain TextEdit here — this push is unannotated DocumentChanges regardless.
        //
        // Version-stamped: this push is what actually applies the edit in VS, so
        // it is the one emission where a stale-document check protects real content. `null` for a
        // document VS has not opened is the spec's own meaning ("the content on disk is the
        // master"), which is the common case here — a rename routinely touches closed .feature
        // files and a .cs file VS never opened against this server.
        //
        // Encoded for the client only here, on the way out: the builder's own edits stay plain,
        // because the server applies them to its copies of the closed feature files.
        var pushParams = new ApplyWorkspaceEditParams
        {
            Edit = ClientEditEncoding.Encode(new WorkspaceEdit
            {
                DocumentChanges = new Container<WorkspaceEditDocumentChange>(
                    builder.GetEditsByUri().Select(kvp => new WorkspaceEditDocumentChange(new TextDocumentEdit
                    {
                        TextDocument = new OptionalVersionedTextDocumentIdentifier
                        {
                            Uri = kvp.Key,
                            Version = ResolveDocumentVersion(kvp.Key)
                        },
                        Edits = new TextEditContainer(kvp.Value)
                    })))
            }, _clientIdeContext.Behaviours)!
        };

        var response = await _languageServer.SendRequest(LspStandardMethodNames.WorkspaceApplyEdit, pushParams)
            .Returning<ApplyWorkspaceEditResponse>(cancellationToken);

        if (response is { Applied: true })
            _logger.LogVerbose("RenamePostApplyCoordinator: VS applied workspace/applyEdit");
        else
            _logger.LogWarning($"RenamePostApplyCoordinator: VS rejected workspace/applyEdit (reason: '{response?.FailureReason}') — not refreshing server caches");

        return response;
    }

    /// <summary>
    /// The LSP document version an edit for <paramref name="uri"/> is computed against, or
    /// <see langword="null"/> when the client has not opened it — see
    /// <see cref="RenameHandler.ResolveDocumentVersion"/>, which this mirrors for the VS push.
    /// </summary>
    private int? ResolveDocumentVersion(DocumentUri uri)
        => _documentBuffer.TryGet(uri, out var buffer) ? buffer?.Version : null;

    /// <summary>
    /// Computes the post-rename text of every feature file <paramref name="builder"/> edits that is
    /// closed now, by applying the edits to the file's text on disk.
    /// </summary>
    /// <remarks>
    /// Done when the rename is staged, before the response reaches the client: the edits were built
    /// against this same disk text, and the client hasn't applied them yet. At commit time the disk
    /// can't be trusted either way. A client applies edits to a closed file in memory and may not
    /// have saved them, so the disk can still hold the old text. Or it has saved them, and applying
    /// the edits again would apply them twice.
    /// </remarks>
    private IReadOnlyDictionary<string, string> ComputeClosedFeatureTexts(WorkspaceEditBuilder builder)
    {
        var texts = new Dictionary<string, string>();
        foreach (var (uri, edits) in builder.GetEditsByUri())
        {
            var path = uri.GetFileSystemPath();
            if (!IsFeatureFile(path) || _documentBuffer.TryGet(uri, out _))
                continue;

            string text;
            try
            {
                text = _fileSystem.File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning($"RenamePostApplyCoordinator: could not read closed '{uri}' to stage its post-rename text: {ex.Message}");
                continue;
            }

            var newText = TextEditApplier.Apply(text, edits);
            if (newText is null)
            {
                _logger.LogWarning($"RenamePostApplyCoordinator: the rename's edits do not fit closed '{uri}' as it is on disk; it will only be invalidated.");
                continue;
            }

            texts[uri.ToString()] = newText;
        }
        return texts;
    }

    /// <summary>
    /// Brings the match cache of CLOSED feature files the rename modified up to date: invalidates
    /// each one, then re-derives it from its staged post-rename text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When a feature file is closed at rename time, no didChange notification fires, so nothing
    /// else re-derives it: invalidating alone would drop it from Find Usages, usage counts and later
    /// renames until the next scan of its project.
    /// </para>
    /// <para>
    /// OPEN files are skipped: applying the edit already triggers a real textDocument/didChange,
    /// which reparses and rebuilds the match cache through the normal sync pipeline. Invalidating
    /// here too would race with that rebuild, and losing that race leaves the cache empty with
    /// nothing left to repopulate it, since the file's content isn't changing again (seen live as
    /// inlay hints disappearing for the whole file after a rename).
    /// </para>
    /// </remarks>
    private async Task<int> RefreshClosedFeatureFilesAsync(PendingCommit pending)
    {
        var rewritten = 0;
        foreach (var changedUri in pending.Builder.TouchedUris)
        {
            if (!IsFeatureFile(changedUri.GetFileSystemPath()) || _documentBuffer.TryGet(changedUri, out _))
                continue;

            rewritten++;

            // The rename changed this closed file's text, and no didChange will report it.
            var generation = _documentGenerations.Bump(changedUri.ToString());
            _matchService.InvalidateAllForDocument(changedUri.ToString());

            if (pending.ClosedFeatureTexts.TryGetValue(changedUri.ToString(), out var newText))
            {
                // The staged text is exactly the content this bump records.
                await _taggerService.ScanClosedFileForAllOwnersAsync(changedUri, newText, generation).ConfigureAwait(false);
                _logger.LogVerbose($"RenamePostApplyCoordinator: re-derived closed '{changedUri}' from its post-rename text");
            }
            else
            {
                _logger.LogVerbose($"RenamePostApplyCoordinator: invalidated match cache for closed '{changedUri}'");
            }
        }

        return rewritten;
    }

    private static bool IsFeatureFile([NotNullWhen(true)] string? path)
        => !string.IsNullOrEmpty(path) && path.EndsWith(".feature", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Self-refreshes the C# binding registry for the edited .cs file directly, rather than
    /// relying on a client-echoed textDocument/didChange: a closed .cs file is edited in the
    /// client's in-memory document without ever being opened against the LSP server, so it never
    /// round-trips one. No-op when <paramref name="csFileUri"/> or <paramref name="newCsText"/> is
    /// <see langword="null"/> (no .cs edit was built).
    /// </summary>
    private async Task RefreshCSharpRegistryAsync(DocumentUri? csFileUri, string? newCsText, CancellationToken cancellationToken)
    {
        if (csFileUri is null || newCsText == null)
            return;

        // Cache updated before the discovery call, not after: UpdateFromSourceAsync has its own
        // staleness short-circuit that compares its `text` parameter against the live-text cache's
        // current content (see its remarks), so the cache must already reflect this edit's text by
        // the time that call runs, or it would look superseded and be skipped.
        _csharpFileTextCache.Update(csFileUri, newCsText);
        await _csharpDiscoveryService.UpdateFromSourceAsync(csFileUri, newCsText, isOpen: false, cancellationToken);
        _logger.LogVerbose($"RenamePostApplyCoordinator: refreshed C# binding registry for '{csFileUri}'");
    }
}
