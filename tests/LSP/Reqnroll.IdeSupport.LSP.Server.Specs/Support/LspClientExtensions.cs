using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Server.Features.Definition;
using Reqnroll.IdeSupport.LSP.Server.Features.FindUnusedStepDefinitions;
using Reqnroll.IdeSupport.LSP.Server.Features.References;
using Reqnroll.IdeSupport.LSP.Server.Features.Rename;
using Reqnroll.IdeSupport.LSP.Server.Features.TestTargets;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.Support;

/// <summary>
/// Thin convenience wrappers that send raw LSP messages by method name, so the specs do not
/// depend on which strongly-typed extension methods a given OmniSharp version exposes.
/// </summary>
public static class LspClientExtensions
{
    public static void OpenDocument(this ILanguageClient client, DocumentUri uri, int version, string text)
        => client.SendNotification("textDocument/didOpen", new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = uri,
                Version = version,
                LanguageId = "Gherkin",
                Text = text
            }
        });

    public static void ChangeDocument(this ILanguageClient client, DocumentUri uri, int version, string text)
        => client.SendNotification("textDocument/didChange", new DidChangeTextDocumentParams
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = uri, Version = version },
            ContentChanges = new Container<TextDocumentContentChangeEvent>(
                new TextDocumentContentChangeEvent { Text = text })
        });

    /// <summary>Opens a C# document (languageId <c>csharp</c>), used to drive Roslyn binding discovery.</summary>
    public static void OpenCSharpDocument(this ILanguageClient client, DocumentUri uri, int version, string text)
        => client.SendNotification("textDocument/didOpen", new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = uri,
                Version = version,
                LanguageId = "csharp",
                Text = text
            }
        });

    /// <summary>Changes a C# document with the full updated text (full-sync), driving re-discovery.</summary>
    public static void ChangeCSharpDocument(this ILanguageClient client, DocumentUri uri, int version, string text)
        => client.ChangeDocument(uri, version, text);

    public static void CloseDocument(this ILanguageClient client, DocumentUri uri)
        => client.SendNotification("textDocument/didClose", new DidCloseTextDocumentParams
        {
            TextDocument = new TextDocumentIdentifier { Uri = uri }
        });

    public static Task<SemanticTokens?> RequestSemanticTokensAsync(
        this ILanguageClient client, DocumentUri uri, CancellationToken ct = default)
        => client.SendRequest("textDocument/semanticTokens/full",
                new SemanticTokensParams { TextDocument = new TextDocumentIdentifier { Uri = uri } })
            .Returning<SemanticTokens?>(ct);

    public static Task<SemanticTokens?> RequestSemanticTokensRangeAsync(
        this ILanguageClient client, DocumentUri uri, LspRange range, CancellationToken ct = default)
        => client.SendRequest("textDocument/semanticTokens/range",
                new SemanticTokensRangeParams { TextDocument = new TextDocumentIdentifier { Uri = uri }, Range = range })
            .Returning<SemanticTokens?>(ct);

    public static void SendProjectLoaded(this ILanguageClient client, object payload)
        => client.SendNotification("reqnroll/projectLoaded", payload);

    public static void SendProjectUnloaded(this ILanguageClient client, object payload)
        => client.SendNotification("reqnroll/projectUnloaded", payload);

    public static void SendProjectFiles(this ILanguageClient client, object payload)
        => client.SendNotification("reqnroll/projectFiles", payload);

    public static Task<LocationOrLocationLinks?> RequestReferencesAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest("textDocument/references",
                new ReferenceParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                    Context      = new ReferenceContext { IncludeDeclaration = false }
                })
            .Returning<LocationOrLocationLinks?>(ct);

    /// <summary>Sends <c>textDocument/definition</c> (F5 — Go To Step Definition).</summary>
    public static Task<LocationOrLocationLinks?> RequestDefinitionAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character)
        => client.SendRequest("textDocument/definition",
                new DefinitionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character)
                })
            .Returning<LocationOrLocationLinks?>(CancellationToken.None);

    /// <summary>Sends <c>textDocument/inlayHint</c> for a line range (F23 — Inlay Hints).</summary>
    public static Task<InlayHintContainer?> RequestInlayHintsAsync(
        this ILanguageClient client, DocumentUri uri, int startLine, int endLine)
        => client.SendRequest("textDocument/inlayHint",
                new InlayHintParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Range        = new LspRange(startLine, 0, endLine, 0)
                })
            .Returning<InlayHintContainer?>(CancellationToken.None);

    /// <summary>Sends <c>reqnroll/resolveTestTargets</c> for a range (F26 — Test Runner Integration).</summary>
    public static Task<ResolveTestTargetsResponse?> RequestResolveTestTargetsAsync(
        this ILanguageClient client, DocumentUri uri, int startLine, int endLine)
        => client.SendRequest("reqnroll/resolveTestTargets",
                new ResolveTestTargetsParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Range        = new LspRange(startLine, 0, endLine, 0)
                })
            .Returning<ResolveTestTargetsResponse?>(CancellationToken.None);

    /// <summary>Sends <c>reqnroll/findMatchingScenarios</c> (F24 — Hook Match CodeLens navigation).</summary>
    public static Task<FindMatchingScenariosResponse?> RequestFindMatchingScenariosAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character)
        => client.SendRequest("reqnroll/findMatchingScenarios",
                new TextDocumentPositionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character)
                })
            .Returning<FindMatchingScenariosResponse?>(CancellationToken.None);

    /// <summary>
    /// Sends a <c>reqnroll/findStepUsages</c> request.
    /// Returns <see langword="null"/> when the caret is not on a binding (three-state contract).
    /// </summary>
    public static Task<FindStepUsagesResponse?> RequestFindStepUsagesAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest("reqnroll/findStepUsages",
                new ReferenceParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                    Context      = new ReferenceContext { IncludeDeclaration = false }
                })
            .Returning<FindStepUsagesResponse?>(ct);

    /// <summary>Sends a <c>reqnroll/findStepDefinitions</c> request: the bindings of the step at the position.</summary>
    public static Task<FindStepDefinitionsResponse?> RequestFindStepDefinitionsAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest("reqnroll/findStepDefinitions",
                new TextDocumentPositionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                })
            .Returning<FindStepDefinitionsResponse?>(ct);

    /// <summary>Sends a <c>reqnroll/findHooks</c> request (F17 — Hook Navigation).</summary>
    public static Task<FindHooksResponse?> RequestFindHooksAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest("reqnroll/findHooks",
                new TextDocumentPositionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                })
            .Returning<FindHooksResponse?>(ct);

    /// <summary>
    /// Sends a <c>reqnroll/findHooks</c> request as a client that can navigate by method identity
    /// does: with <c>includeUnresolved</c>, so hooks with no source file on this machine are returned.
    /// </summary>
    public static Task<FindHooksResponse?> RequestFindHooksIncludingUnresolvedAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest("reqnroll/findHooks",
                new FindHooksParams
                {
                    TextDocument      = new TextDocumentIdentifier { Uri = uri },
                    Position          = new Position(line, character),
                    IncludeUnresolved = true,
                })
            .Returning<FindHooksResponse?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/codeLens</c> request (F18 — Step Code Lens).
    /// Returns a CodeLens array for .cs files with step-binding attributes,
    /// or <see langword="null"/> for non-.cs files.
    /// </summary>
    public static Task<CodeLens[]?> RequestCodeLensAsync(
        this ILanguageClient client, DocumentUri uri, CancellationToken ct = default)
        => client.SendRequest("textDocument/codeLens",
                new CodeLensParams { TextDocument = new TextDocumentIdentifier { Uri = uri } })
            .Returning<CodeLens[]?>(ct);

    /// <summary>
    /// Sends a <c>codeLens/resolve</c> request — the follow-up a spec-compliant
    /// client makes for a lens whose <c>Command</c> came back unset from <c>textDocument/codeLens</c>
    /// (the deferred-resolve path, non-VS clients only; see <c>StepCodeLensHandler</c>/
    /// <c>HookMatchCountCodeLensHandler</c> remarks).
    /// </summary>
    public static Task<CodeLens?> RequestCodeLensResolveAsync(
        this ILanguageClient client, CodeLens lens, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.CodeLensResolve, lens).Returning<CodeLens?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/formatting</c> request (F11 — Document Auto-formatting).
    /// </summary>
    public static Task<TextEdit[]?> RequestFormattingAsync(
        this ILanguageClient client, DocumentUri uri,
        int tabSize = 4, bool insertSpaces = true, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentFormatting,
                new DocumentFormattingParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Options = new FormattingOptions { TabSize = tabSize, InsertSpaces = insertSpaces }
                })
            .Returning<TextEdit[]?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/rangeFormatting</c> request (F11 — Document Auto-formatting).
    /// </summary>
    public static Task<TextEdit[]?> RequestRangeFormattingAsync(
        this ILanguageClient client, DocumentUri uri,
        int startLine, int endLine,
        int tabSize = 4, bool insertSpaces = true, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentRangeFormatting,
                new DocumentRangeFormattingParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Range = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(
                        new Position(startLine, 0), new Position(endLine, 0)),
                    Options = new FormattingOptions { TabSize = tabSize, InsertSpaces = insertSpaces }
                })
            .Returning<TextEdit[]?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/onTypeFormatting</c> request (F12 — Table Auto-formatting).
    /// </summary>
    public static Task<TextEdit[]?> RequestOnTypeFormattingAsync(
        this ILanguageClient client, DocumentUri uri,
        int line, int character, string triggerCharacter,
        int tabSize = 4, bool insertSpaces = true, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentOnTypeFormatting,
                new DocumentOnTypeFormattingParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                    Character    = triggerCharacter,
                    Options      = new FormattingOptions { TabSize = tabSize, InsertSpaces = insertSpaces }
                })
            .Returning<TextEdit[]?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/documentSymbol</c> request (F9 — Document Outline).
    /// Returns the nested symbol hierarchy for the given feature file.
    /// </summary>
    public static Task<SymbolInformationOrDocumentSymbolContainer?> RequestDocumentSymbolAsync(
        this ILanguageClient client, DocumentUri uri, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentDocumentSymbol,
                new DocumentSymbolParams { TextDocument = new TextDocumentIdentifier { Uri = uri } })
            .Returning<SymbolInformationOrDocumentSymbolContainer?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/completion</c> request (F7 keyword completion, F8 step completion).
    /// </summary>
    public static Task<CompletionList?> RequestCompletionAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character,
        CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentCompletion,
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character)
                })
            .Returning<CompletionList?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/foldingRange</c> request (F10 — Code Folding).
    /// Returns the foldable region ranges for the given feature file.
    /// </summary>
    public static Task<Container<FoldingRange>?> RequestFoldingRangeAsync(
        this ILanguageClient client, DocumentUri uri, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentFoldingRange,
                new FoldingRangeRequestParam { TextDocument = new TextDocumentIdentifier { Uri = uri } })
            .Returning<Container<FoldingRange>?>(ct);

    /// <summary>
    /// Sends a <c>workspace/executeCommand</c> request (F13 — Comment/Uncomment).
    /// </summary>
    public static Task RequestCommandAsync(
        this ILanguageClient client, ExecuteCommandParams commandParams, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.WorkspaceExecuteCommand, commandParams)
            .Returning<Unit>(ct);

    /// <summary>
    /// Sends a <c>textDocument/codeAction</c> request (F6 — Define Steps).
    /// Returns the code actions available at <paramref name="range"/> in the given document,
    /// or <see langword="null"/> when no actions are offered.
    /// </summary>
    public static Task<CommandOrCodeActionContainer?> RequestCodeActionsAsync(
        this ILanguageClient client, DocumentUri uri, LspRange range, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentCodeAction,
                new CodeActionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Range        = range,
                    Context      = new CodeActionContext()
                })
            .Returning<CommandOrCodeActionContainer?>(ct);

    /// <summary>
    /// Sends a <c>workspace/didChangeWatchedFiles</c> notification with a single Deleted event
    /// for the given <c>.cs</c> URI, simulating what VS Code's LSP client sends when a source
    /// file is removed from disk.
    /// </summary>
    public static void NotifyCsFileDeleted(this ILanguageClient client, DocumentUri uri)
        => client.NotifyWatchedFileChanged(uri, FileChangeType.Deleted);

    /// <summary>Sends a <c>workspace/didChangeWatchedFiles</c> notification with a single event for <paramref name="uri"/>.</summary>
    public static void NotifyWatchedFileChanged(this ILanguageClient client, DocumentUri uri, FileChangeType changeType)
        => client.SendNotification(LspStandardMethodNames.WorkspaceDidChangeWatchedFiles, new DidChangeWatchedFilesParams
        {
            Changes = new Container<FileEvent>(
                new FileEvent { Uri = uri, Type = changeType })
        });

    /// <summary>
    /// Sends a <c>workspace/didChangeWatchedFiles</c> notification with a single Changed event for
    /// <paramref name="uri"/>, as a client does when a watched file is saved.
    /// </summary>
    public static void NotifyFileChanged(this ILanguageClient client, DocumentUri uri)
        => client.NotifyFilesChanged(uri);

    /// <summary>
    /// Sends one <c>workspace/didChangeWatchedFiles</c> notification with a Changed event for each of
    /// <paramref name="uris"/>, as a client does after a branch switch.
    /// </summary>
    public static void NotifyFilesChanged(this ILanguageClient client, params DocumentUri[] uris)
        => client.SendNotification(LspStandardMethodNames.WorkspaceDidChangeWatchedFiles, new DidChangeWatchedFilesParams
        {
            Changes = new Container<FileEvent>(
                uris.Select(uri => new FileEvent { Uri = uri, Type = FileChangeType.Changed }))
        });

    /// <summary>
    /// Sends a <c>reqnroll/findUnusedStepDefinitions</c> request (F15 — Find Unused).
    /// Returns binding expressions with zero matching feature steps across the workspace.
    /// </summary>
    public static Task<FindUnusedStepDefinitionsResponse?> RequestFindUnusedStepDefinitionsAsync(
        this ILanguageClient client, CancellationToken ct = default)
        => client.SendRequest(CustomLspMethodNames.ReqnrollFindUnusedStepDefinitions,
                new FindUnusedStepDefinitionsParams())
            .Returning<FindUnusedStepDefinitionsResponse?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/prepareRename</c> request (F16 — Step Rename).
    /// Returns the renameable range if the cursor is on a step binding, else null. A
    /// <c>.feature</c>-triggered result carries a <see cref="PlaceholderRange"/> (the abstract
    /// expression, not the concrete step text) rather than a bare <see cref="LspRange"/>, so the
    /// client highlights the expression.
    /// </summary>
    public static Task<RangeOrPlaceholderRange?> RequestPrepareRenameAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentPrepareRename,
                new PrepareRenameParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character)
                })
            .Returning<RangeOrPlaceholderRange?>(ct);

    /// <summary>
    /// Sends a <c>textDocument/rename</c> request (F16 — Step Rename).
    /// Returns a WorkspaceEdit covering all .feature and .cs edits required to rename the step.
    /// </summary>
    public static Task<WorkspaceEdit?> RequestRenameAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, string newName,
        CancellationToken ct = default)
        => client.SendRequest(LspStandardMethodNames.TextDocumentRename,
                new RenameParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character),
                    NewName      = newName
                })
            .Returning<WorkspaceEdit?>(ct);

    /// <summary>
    /// Sends a <c>reqnroll/renameTargets</c> request (F16 — multi-attribute picker).
    /// Returns all renameable binding attributes at the cursor for the user to choose from.
    /// </summary>
    public static Task<RenameTargetsResponse?> RequestRenameTargetsAsync(
        this ILanguageClient client, DocumentUri uri, int line, int character, CancellationToken ct = default)
        => client.SendRequest(CustomLspMethodNames.ReqnrollRenameTargets,
                new TextDocumentPositionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = uri },
                    Position     = new Position(line, character)
                })
            .Returning<RenameTargetsResponse?>(ct);

    /// <summary>
    /// Sends a <c>reqnroll/selectRenameTarget</c> notification (F16).
    /// Pre-selects which attribute to rename before the next <c>textDocument/rename</c>.
    /// </summary>
    public static void SendSelectRenameTarget(
        this ILanguageClient client, string uri, int version, int attributeIndex)
        => client.SendNotification(CustomLspMethodNames.ReqnrollSelectRenameTarget,
                new SelectRenameTargetParams { Uri = uri, Version = version, AttributeIndex = attributeIndex });
}
