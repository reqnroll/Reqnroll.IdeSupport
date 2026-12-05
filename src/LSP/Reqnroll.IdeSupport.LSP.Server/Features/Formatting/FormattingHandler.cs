using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common.Configuration.EditorConfig;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.LSP.Core.Formatting;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Protocol;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Features.Formatting;

/// <summary>
/// Handles <c>textDocument/formatting</c> and <c>textDocument/rangeFormatting</c>
/// LSP requests for <c>.feature</c> files (Document auto-formatting).
/// </summary>
public sealed class FormattingHandler
    : IDocumentFormattingHandler, IDocumentRangeFormattingHandler, IDocumentOnTypeFormattingHandler
{
    private readonly IDocumentBufferService _documentBufferService;
    private readonly IEditorConfigOptionsProvider _editorConfigOptionsProvider;
    private readonly ILspWorkspaceScopeManager _scopeManager;
    private readonly IIdeSupportLogger _logger;
    private readonly ILspTelemetryService? _telemetryService;
    private readonly IOperationDurationRecorder _recorder;
    private readonly IGherkinDocumentFormatter _formatter;
    private readonly ClientIdeContext? _clientIde;

    // Scheme is set explicitly (not just Pattern) because Rider's client-side document-selector
    // matcher for the formatting-exclusivity check (decompiled from LspServerImpl: the private
    // helper backing doesServerExplicitlyWantToFormatThisFile) requires each DocumentFilter's
    // scheme to literally equal "file" before even looking at language/pattern — a filter with
    // scheme left unset is skipped entirely, silently making the dynamic registration invisible
    // to that specific check (other capabilities' selector matching isn't affected by this).
    private static readonly TextDocumentSelector FeatureSelector = new(
        new TextDocumentFilter { Scheme = "file", Pattern = DocumentGlobPatterns.FeatureFilePattern });

    /// <summary>Initializes a new instance of the <see cref="FormattingHandler"/> class.</summary>
    public FormattingHandler(
        IDocumentBufferService documentBufferService,
        IEditorConfigOptionsProvider editorConfigOptionsProvider,
        ILspWorkspaceScopeManager scopeManager,
        IIdeSupportLogger logger,
        ILspTelemetryService? telemetryService = null,
        IOperationDurationRecorder? recorder = null,
        IGherkinDocumentFormatter? formatter = null,
        ClientIdeContext? clientIde = null)
    {
        _documentBufferService = documentBufferService;
        _editorConfigOptionsProvider = editorConfigOptionsProvider;
        _scopeManager = scopeManager;
        _logger = logger;
        _formatter = formatter ?? new GherkinDocumentFormatter();
        _telemetryService = telemetryService;
        _recorder = recorder ?? NullOperationDurationRecorder.Instance;
        _clientIde = clientIde;
    }

    // ── IDocumentFormattingHandler ────────────────────────────────────────────

    /// <summary>Builds the LSP registration options advertising whole-document formatting support for <c>.feature</c> files.</summary>
    public DocumentFormattingRegistrationOptions GetRegistrationOptions(
        DocumentFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new() { DocumentSelector = FeatureSelector };

    /// <summary>Handles a <c>textDocument/formatting</c> request for Gherkin document formatting.</summary>
    public async Task<TextEditContainer?> Handle(DocumentFormattingParams request, CancellationToken ct)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.TextDocumentFormatting, request.TextDocument.Uri);
        var filePath = request.TextDocument.Uri.GetFileSystemPath();
        _logger.LogInfo($"Document auto-formatting textDocument/formatting: {request.TextDocument.Uri}");
        var (result, editCount, lineCount) = await FormatDocumentAsync(request.TextDocument.Uri, filePath, request.Options,
            startLine: null, endLine: null, isSelection: false).ConfigureAwait(false);

        // Telemetry
        _telemetryService?.SendEvent(TelemetryEvents.CommandAutoFormatDocument, new()
        {
            ["IsSelectionFormatting"] = false,
            [TelemetryProperties.EditCount] = editCount,
            [TelemetryProperties.DocumentLineBucket] = TelemetryBuckets.LineCount(lineCount),
        });

        return result;
    }

    // ── IDocumentRangeFormattingHandler ──────────────────────────────────────

    /// <summary>Builds the LSP registration options advertising range formatting support for <c>.feature</c> files.</summary>
    public DocumentRangeFormattingRegistrationOptions GetRegistrationOptions(
        DocumentRangeFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new() { DocumentSelector = FeatureSelector };

    /// <summary>Handles a <c>textDocument/range-formatting</c> request for Gherkin document formatting.</summary>
    public async Task<TextEditContainer> Handle(DocumentRangeFormattingParams request, CancellationToken ct)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.TextDocumentRangeFormatting, request.TextDocument.Uri);
        var filePath = request.TextDocument.Uri.GetFileSystemPath();
        _logger.LogInfo($"Document auto-formatting textDocument/rangeFormatting: {request.TextDocument.Uri}");
        var (formatted, editCount, lineCount) = await FormatDocumentAsync(
            request.TextDocument.Uri, filePath, request.Options,
            startLine: (int)request.Range.Start.Line,
            endLine: (int)request.Range.End.Line,
            isSelection: true).ConfigureAwait(false);
        var result = formatted ?? new TextEditContainer();

        // Telemetry
        _telemetryService?.SendEvent(TelemetryEvents.CommandAutoFormatDocument, new()
        {
            ["IsSelectionFormatting"] = true,
            [TelemetryProperties.EditCount] = editCount,
            [TelemetryProperties.DocumentLineBucket] = TelemetryBuckets.LineCount(lineCount),
        });

        return result;
    }

    // ── IDocumentOnTypeFormattingHandler ─────────────────────────────────────

    /// <summary>Builds the LSP registration options advertising on-type formatting for <c>.feature</c> files, triggered by <c>|</c> and by newline/tab.</summary>
    public DocumentOnTypeFormattingRegistrationOptions GetRegistrationOptions(
        DocumentOnTypeFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new()
        {
            DocumentSelector      = FeatureSelector,
            FirstTriggerCharacter = "|",
            MoreTriggerCharacter  = new Container<string>("\n", "\t")
        };

    /// <summary>Handles a <c>textDocument/on-type-formatting</c> request for Gherkin document formatting.</summary>
    public Task<TextEditContainer?> Handle(DocumentOnTypeFormattingParams request, CancellationToken ct)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.TextDocumentOnTypeFormatting, request.TextDocument.Uri);
        var filePath = request.TextDocument.Uri.GetFileSystemPath();
        _logger.LogInfo($"textDocument/onTypeFormatting: trigger='{request.Character}' {request.TextDocument.Uri}");

        if (!_documentBufferService.TryGet(request.TextDocument.Uri, out var buffer) || buffer is null)
            return Task.FromResult<TextEditContainer?>(new TextEditContainer());

        var text = buffer.Text;
        var lineEnding = DetectLineEnding(text);
        var allLines = SplitLines(text);
        var cursorLine = (int)request.Position.Line;

        var tableRange = GherkinTableLocator.FindTableLineRange(allLines, cursorLine);
        if (tableRange is null)
            return Task.FromResult<TextEditContainer?>(new TextEditContainer());

        var configuration = ConfigurationFor(request.TextDocument.Uri);
        var formatSettings = GherkinFormatSettings.FromLspOptions(
            (int)request.Options.TabSize,
            request.Options.InsertSpaces,
            _editorConfigOptionsProvider,
            filePath ?? string.Empty,
            configuration);

        var gherkinDocument = ParseDocument(request.TextDocument.Uri, text);
        var tableNode = GherkinTableLocator.FindTableAtLine(gherkinDocument, tableRange.Value.Start);
        if (tableNode is null)
            return Task.FromResult<TextEditContainer?>(new TextEditContainer());

        // Preserve the actual indentation of the table rows rather than recomputing from AST levels.
        var firstRowLine = allLines[tableRange.Value.Start];
        var actualIndent = firstRowLine[..(firstRowLine.Length - firstRowLine.TrimStart().Length)];

        var (editStart, tableEnd) = tableRange.Value;
        editStart = Math.Max(0, Math.Min(editStart, allLines.Length - 1));
        tableEnd  = Math.Max(editStart, Math.Min(tableEnd, allLines.Length - 1));

        // For the \n trigger: cursor is on a blank line below the table.
        // Extend the edit range to include the cursor line so VS accepts the response —
        // some LSP clients reject onTypeFormatting edits that don't touch the cursor position.
        bool cursorBelowTable = tableEnd < cursorLine && cursorLine < allLines.Length;
        int editEnd = cursorBelowTable ? Math.Min(cursorLine, allLines.Length - 1) : tableEnd;

        // Capture original end-line length BEFORE the formatter mutates allLines in-place.
        // DocumentLinesEditBuffer.SetLine writes back to the same array, so querying
        // allLines[editEnd].Length after FormatTable returns the formatted (wrong) length.
        var originalEditEndLineLength = allLines[editEnd].Length;

        var linesBuffer = new DocumentLinesEditBuffer(allLines, editStart, tableEnd);
        _formatter.FormatTable(linesBuffer, tableNode, formatSettings, actualIndent);

        var formattedLines = linesBuffer.GetEditedLines();
        // When cursor is below the table the edit range ends at (cursorLine, 0).
        // The trailing line ending ensures the replacement covers lines editStart-(tableEnd)
        // plus their terminators, leaving the blank cursor line intact.
        var formattedText = cursorBelowTable
            ? string.Join(lineEnding, formattedLines) + lineEnding
            : string.Join(lineEnding, formattedLines);

        var editRange = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(
            new Position(editStart, 0),
            new Position(editEnd, originalEditEndLineLength));

        var edits = new TextEditContainer(new TextEdit { Range = editRange, NewText = formattedText });

        // On-type formatting is applied by the client's own LSP client, so its edit is encoded
        // for it. Whole-document and range formatting are not: Visual Studio's extension sends
        // those requests itself and applies the plain text it gets back.
        return Task.FromResult(_clientIde is null ? edits : ClientEditEncoding.Encode(edits, _clientIde.Behaviours));
    }

    // ── Shared implementation ─────────────────────────────────────────────────

    // EditCount counts edits that change the text (0 = the range was already formatted); LineCount is the
    // document's line count, 0 for an empty document. Both feed telemetry only. An unknown document or one
    // with no parsable Feature is rejected via EditRejected; empty/already-formatted
    // documents return an empty or no-op edit instead.
    private Task<(TextEditContainer? Edits, int EditCount, int LineCount)> FormatDocumentAsync(
        OmniSharp.Extensions.LanguageServer.Protocol.DocumentUri uri,
        string? filePath,
        FormattingOptions lspOptions,
        int? startLine,
        int? endLine,
        bool isSelection)
    {
        if (!_documentBufferService.TryGet(uri, out var buffer) || buffer is null)
        {
            _logger.LogWarning($"Formatting requested for unknown document: {uri}");
            if (!IsFeatureFile(uri))
                return Task.FromResult<(TextEditContainer?, int, int)>((new TextEditContainer(), 0, 0));
            SendRejectedTelemetry(isSelection, "DocumentUnknown", lineCount: null);
            throw EditRejected.Error("The document is not open in the Reqnroll language server, so it cannot be formatted.", "document");
        }

        var text = buffer.Text;
        var lineEnding = DetectLineEnding(text);
        var allLines = SplitLines(text);

        // Nothing to format is a normal "no change" result, not a rejection.
        if (allLines.Length == 0 || string.IsNullOrWhiteSpace(text))
            return Task.FromResult<(TextEditContainer?, int, int)>((new TextEditContainer(), 0, 0));

        var configuration = ConfigurationFor(uri);
        var formatSettings = GherkinFormatSettings.FromLspOptions(
            (int)lspOptions.TabSize,
            lspOptions.InsertSpaces,
            _editorConfigOptionsProvider,
            filePath ?? string.Empty,
            configuration);

        var gherkinDocument = ParseDocument(uri, text);
        if (gherkinDocument?.Feature == null)
        {
            // Only a .feature file is ours to reject; any other document is simply not formattable.
            if (!IsFeatureFile(uri))
                return Task.FromResult<(TextEditContainer?, int, int)>((new TextEditContainer(), 0, allLines.Length));

            // Unlike an already-formatted document, this is something the user can fix (a missing or
            // unparsable Feature header), so it is a rejection rather than a silent empty edit.
            _logger.LogInfo($"Formatting rejected for {uri}: no Feature could be parsed.");
            SendRejectedTelemetry(isSelection, "NoFeatureParsed", allLines.Length);
            throw EditRejected.Error("The document cannot be formatted because no Feature could be parsed. Check the file for syntax errors.", "document");
        }

        var editStart = startLine ?? 0;
        var editEnd = endLine ?? (allLines.Length - 1);

        // Clamp range to valid bounds
        editStart = Math.Max(0, Math.Min(editStart, allLines.Length - 1));
        editEnd = Math.Max(editStart, Math.Min(editEnd, allLines.Length - 1));

        // Capture original end-line length BEFORE the formatter mutates allLines in-place.
        var originalEditEndLineLength = allLines[editEnd].Length;
        var lineCount = allLines.Length;
        var originalText = string.Join(lineEnding, allLines[editStart..(editEnd + 1)]);

        var linesBuffer = new DocumentLinesEditBuffer(allLines, editStart, editEnd);
        _formatter.FormatGherkinDocument(gherkinDocument, linesBuffer, formatSettings);

        var formattedLines = linesBuffer.GetEditedLines();
        var formattedText = string.Join(lineEnding, formattedLines);

        var editRange = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(
            new Position(editStart, 0),
            new Position(editEnd, originalEditEndLineLength));

        return Task.FromResult<(TextEditContainer?, int, int)>((
            new TextEditContainer(new TextEdit { Range = editRange, NewText = formattedText }),
            string.Equals(originalText, formattedText, StringComparison.Ordinal) ? 0 : 1,
            lineCount));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IdeSupportConfiguration ConfigurationFor(DocumentUri uri) =>
        _scopeManager.ResolvePrimaryOwner(uri)?.GetIdeSupportConfiguration() ?? new IdeSupportConfiguration();

    private IdeSupportGherkinDocument ParseDocument(DocumentUri uri, string text)
    {
        var language = ProjectFeatureLanguage.For(_scopeManager.ResolvePrimaryOwner(uri));
        var dialectProvider = ReqnrollGherkinDialectProvider.Get(language);
        var parser = new IdeSupportGherkinParser(dialectProvider, NullLspTelemetryService.Instance);
        parser.ParseAndCollectErrors(text, _logger, out var gherkinDocument, out _);
        return gherkinDocument;
    }

    // A rejected format still counts as a use of the command, flagged like a rejected
    // rename: Erroneous + Reason. EditCount is omitted (nothing was computed); the line bucket is only
    // sent when the document is known.
    private void SendRejectedTelemetry(bool isSelection, string reason, int? lineCount)
    {
        var properties = new Dictionary<string, object?>
        {
            ["IsSelectionFormatting"] = isSelection,
            ["Erroneous"] = true,
            ["Reason"] = reason,
        };
        if (lineCount != null)
            properties[TelemetryProperties.DocumentLineBucket] = TelemetryBuckets.LineCount(lineCount.Value);

        _telemetryService?.SendEvent(TelemetryEvents.CommandAutoFormatDocument, properties);
    }

    private static bool IsFeatureFile(OmniSharp.Extensions.LanguageServer.Protocol.DocumentUri uri) =>
        uri.Path.EndsWith(".feature", StringComparison.OrdinalIgnoreCase);

    private static string DetectLineEnding(string text)
    {
        if (text.Contains("\r\n")) return "\r\n";
        if (text.Contains("\r"))   return "\r";
        return "\n";
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();
        return text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
    }
}
