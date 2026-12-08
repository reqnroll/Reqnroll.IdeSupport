using Microsoft.Extensions.DependencyInjection;                        // GetRequiredService
using Nerdbank.Streams;
using Newtonsoft.Json.Linq;                                            // JToken (custom notification capture)
using OmniSharp.Extensions.LanguageServer.Client;                      // LanguageClient factory + option extensions
using OmniSharp.Extensions.LanguageServer.Protocol;                    // WorkspaceNames, DocumentUri
using OmniSharp.Extensions.LanguageServer.Protocol.Client;             // ILanguageClient
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;// SemanticTokensWorkspaceCapability
using OmniSharp.Extensions.LanguageServer.Protocol.Document;           // OnPublishDiagnostics
using OmniSharp.Extensions.LanguageServer.Protocol.Models;             // InitializeResult
using OmniSharp.Extensions.LanguageServer.Protocol.Server;             // ILanguageServer
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities; // TextDocumentSyncOptions
using OmniSharp.Extensions.LanguageServer.Server;                      // LanguageServer factory
using Reqnroll.IdeSupport.LSP.Server.Hosting;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.Support;

/// <summary>
/// Hosts the <em>real</em> Reqnroll LSP server in-process over an in-memory full-duplex pipe
/// and connects an OmniSharp <see cref="ILanguageClient"/> to it, so specs can exercise the
/// actual LSP wire protocol (initialize, didOpen, semanticTokens, custom reqnroll/* notifications,
/// workspace/semanticTokens/refresh) end-to-end.
/// </summary>
/// <remarks>
/// One harness per scenario; Reqnroll disposes it at scenario end.  The server transport is
/// supplied by the spec rather than stdio thanks to <see cref="Program.ConfigureServer"/> being
/// transport-agnostic.
/// </remarks>
public sealed class LspServerHarness : IAsyncDisposable
{
    private IDisposable? _server;
    private ILanguageClient? _client;
    private readonly object _refreshLock = new();
    private int _refreshCount;
    private TaskCompletionSource<int> _refreshSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly object _pushLock = new();
    private readonly List<(string Uri, int TokenCount, int? StartLine, int? EndLine)> _pushes = new();
    private TaskCompletionSource<int> _pushSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ILanguageClient Client =>
        _client ?? throw new InvalidOperationException("Harness not started.");

    /// <summary>The InitializeResult returned by the server (capabilities, server info).</summary>
    public InitializeResult ServerInitializeResult => Client.ServerSettings;

    /// <summary>Runs the server's sweep of answered requests now, rather than waiting for its timer.</summary>
    public void SweepAnsweredRequests() =>
        ((ILanguageServer)_server!).Services.GetRequiredService<AnsweredRequestSweeper>().Sweep();

    /// <summary>
    /// How many incoming requests the server's JSON-RPC layer is still holding. OmniSharp exposes
    /// no way to ask, so this reads its private request table.
    /// </summary>
    public int HeldRequestCount
    {
        get
        {
            var connection = PrivateField(_server!, typeof(LanguageServer), "_connection");
            var inputHandler = PrivateField(connection, connection.GetType(), "_inputHandler");
            return ((System.Collections.ICollection)PrivateField(inputHandler, inputHandler.GetType(), "_requests")).Count;
        }
    }

    private static object PrivateField(object owner, Type declaringType, string name) =>
        declaringType.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(owner)
        ?? throw new InvalidOperationException($"OmniSharp no longer has the field {declaringType.Name}.{name}.");

    /// <summary>
    /// <c>textDocumentSync</c> exactly as the server's <c>initialize</c> response carried it,
    /// captured before any dynamic <c>client/registerCapability</c> is processed. Unlike
    /// <see cref="ServerInitializeResult"/>, which OmniSharp's client updates with dynamic
    /// registrations, this tells a static entry apart from a dynamic one.
    /// </summary>
    public TextDocumentSyncOptions? StaticTextDocumentSync { get; private set; }

    /// <summary>True once the client has seen the <c>initialize</c> response.</summary>
    public bool InitializeResponseSeen { get; private set; }

    /// <summary>Number of workspace/semanticTokens/refresh requests received so far.</summary>
    public int RefreshCount { get { lock (_refreshLock) return _refreshCount; } }

    /// <summary>The <c>reqnroll/semanticTokens</c> push notifications received so far (uri + token count).</summary>
    public IReadOnlyList<(string Uri, int TokenCount)> SemanticTokenPushes
    {
        get { lock (_pushLock) return _pushes.Select(p => (p.Uri, p.TokenCount)).ToArray(); }
    }

    /// <summary>
    /// The <c>reqnroll/semanticTokens</c> pushes received so far with the line range each one covers
    /// (<c>StartLine</c> and <c>EndLine</c> are null for a push carrying the complete token set).
    /// </summary>
    public IReadOnlyList<(string Uri, int TokenCount, int? StartLine, int? EndLine)> SemanticTokenPushDetails
    {
        get { lock (_pushLock) return _pushes.ToArray(); }
    }

    private int _projectDetectedCount;

    /// <summary>How many <c>reqnroll/reqnrollProjectDetected</c> notifications have arrived so far.</summary>
    public int ReqnrollProjectDetectedCount => Volatile.Read(ref _projectDetectedCount);

    private readonly object _telemetryLock = new();
    private readonly List<string> _telemetryEventNames = new();

    /// <summary>The event names of the <c>telemetry/event</c> notifications received so far.</summary>
    public IReadOnlyList<string> TelemetryEventNames
    {
        get { lock (_telemetryLock) return _telemetryEventNames.ToArray(); }
    }

    private readonly object _logMessageLock = new();
    private readonly List<(int Type, string Message)> _logMessages = new();
    private TaskCompletionSource<int> _logMessageSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The <c>reqnroll/logMessage</c> notifications (for the IDE's Reqnroll output pane) received so far.</summary>
    public IReadOnlyList<(int Type, string Message)> ReqnrollLogMessages
    {
        get { lock (_logMessageLock) return _logMessages.ToArray(); }
    }

    /// <summary>Waits until a <c>reqnroll/logMessage</c> matching <paramref name="match"/> has arrived.</summary>
    public async Task<bool> WaitForReqnrollLogMessageAsync(Func<int, string, bool> match, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task signal;
            lock (_logMessageLock)
            {
                if (_logMessages.Any(m => match(m.Type, m.Message)))
                    return true;
                signal = _logMessageSignal.Task;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return false;
            await Task.WhenAny(signal, Task.Delay(remaining)).ConfigureAwait(false);
        }
    }

    private void RecordReqnrollLogMessage(int type, string message)
    {
        TaskCompletionSource<int> previous;
        lock (_logMessageLock)
        {
            _logMessages.Add((type, message));
            previous = _logMessageSignal;
            _logMessageSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult(0);
    }

    private readonly object _clipboardLock = new();
    private readonly List<string> _clipboardTexts = new();
    private TaskCompletionSource<int> _clipboardSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The texts of the <c>reqnroll/copyToClipboard</c> notifications received so far.</summary>
    public IReadOnlyList<string> ClipboardTexts
    {
        get { lock (_clipboardLock) return _clipboardTexts.ToArray(); }
    }

    /// <summary>Waits until a <c>reqnroll/copyToClipboard</c> notification has arrived.</summary>
    public async Task<bool> WaitForClipboardTextAsync(int timeoutMs = 5000)
    {
        Task signal;
        lock (_clipboardLock)
        {
            if (_clipboardTexts.Count > 0)
                return true;
            signal = _clipboardSignal.Task;
        }
        await Task.WhenAny(signal, Task.Delay(timeoutMs)).ConfigureAwait(false);
        lock (_clipboardLock) return _clipboardTexts.Count > 0;
    }

    private void RecordClipboardText(string text)
    {
        TaskCompletionSource<int> previous;
        lock (_clipboardLock)
        {
            _clipboardTexts.Add(text);
            previous = _clipboardSignal;
            _clipboardSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult(0);
    }

    private readonly object _applyEditLock = new();
    private ApplyWorkspaceEditParams? _lastApplyEdit;
    private TaskCompletionSource<int> _applyEditSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SemaphoreSlim? _applyEditHold;

    /// <summary>Withholds the replies to <c>workspace/applyEdit</c> until <see cref="ReleaseApplyEditReplies"/>.</summary>
    public void HoldApplyEditReplies() =>
        _applyEditHold = new SemaphoreSlim(0);

    /// <summary>Sends the replies withheld by <see cref="HoldApplyEditReplies"/>.</summary>
    public void ReleaseApplyEditReplies() => _applyEditHold?.Release();

    public ApplyWorkspaceEditParams? LastApplyEdit
    {
        get { lock (_applyEditLock) return _lastApplyEdit; }
    }

    /// <summary>
    /// Waits until a <c>workspace/applyEdit</c> request has arrived, for edits the server pushes
    /// after it has answered the request that caused them (the Visual Studio rename push).
    /// </summary>
    public async Task<ApplyWorkspaceEditParams?> WaitForApplyEditAsync(int timeoutMs = 5000)
    {
        Task signal;
        lock (_applyEditLock)
        {
            if (_lastApplyEdit is not null)
                return _lastApplyEdit;
            signal = _applyEditSignal.Task;
        }
        await Task.WhenAny(signal, Task.Delay(timeoutMs)).ConfigureAwait(false);
        lock (_applyEditLock) return _lastApplyEdit;
    }

    private readonly object _diagnosticsLock = new();
    private readonly Dictionary<string, PublishDiagnosticsParams> _diagnostics =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _diagnosticsPublishCounts = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource<int> _diagnosticsSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many <c>textDocument/publishDiagnostics</c> notifications have arrived for a URI so far.</summary>
    public int PublishedDiagnosticsCountFor(DocumentUri uri)
    {
        lock (_diagnosticsLock)
            return _diagnosticsPublishCounts.GetValueOrDefault(uri.ToString());
    }

    /// <summary>
    /// The most recent <c>textDocument/publishDiagnostics</c> notification for a URI, or null if
    /// the server has not published for it at all. LSP defines each push as the <em>complete</em>
    /// set for that URI, so only the latest is kept — and "published an empty set" (diagnostics
    /// cleared) is deliberately distinguishable from "never published".
    /// </summary>
    public PublishDiagnosticsParams? PublishedDiagnosticsFor(DocumentUri uri)
    {
        lock (_diagnosticsLock)
            return _diagnostics.TryGetValue(uri.ToString(), out var p) ? p : null;
    }

    /// <param name="clientInfo">
    /// The <c>InitializeParams.ClientInfo</c> the simulated client self-reports. Null
    /// leaves OmniSharp's default (an empty <see cref="ClientInfo"/>, i.e. no name), which is what
    /// every scenario that does not test the ClientInfo fallback wants — the server only reads a name that is
    /// actually present.
    /// </param>
    public async Task StartAsync(
        string workspaceFolder,
        string? ideId = null,
        bool supportsChangeAnnotations = false,
        ClientInfo? clientInfo = null)
    {
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();

        // Start the server first (do not await yet — From() completes once the client's
        // initialize handshake lands).  The --ide identifier does not affect the semantic
        // token legend, but is still threaded through to exercise the startup plumbing.
        var serverTask = LanguageServer.From(options =>
        {
            options.WithInput(serverStream).WithOutput(serverStream);
            Program.ConfigureServer(options, ideId);
        });

        _client = await LanguageClient.From(options =>
        {
            options.WithInput(clientStream).WithOutput(clientStream);
            options.WithRootUri(DocumentUri.FromFileSystemPath(workspaceFolder));

            // What the client claims to be, sent in the initialize request itself.
            // Not set by default so the specs that exercise --ide alone send a handshake without a name.
            if (clientInfo is not null)
                options.WithClientInfo(clientInfo);

            // Snapshot the static textDocumentSync before the server's dynamic registration
            // (sent after `initialized`) can be merged into ServerSettings.
            options.OnInitialized((_, _, response, _) =>
            {
                var sync = response.Capabilities.TextDocumentSync;
                StaticTextDocumentSync = sync?.HasOptions == true
                    ? new TextDocumentSyncOptions { OpenClose = sync.Options!.OpenClose, Change = sync.Options.Change }
                    : null;
                InitializeResponseSeen = true;
                return Task.CompletedTask;
            });
            options.WithWorkspaceFolder(DocumentUri.FromFileSystemPath(workspaceFolder), "test-workspace");

            // Advertise refresh support — the server's SemanticTokensRefreshHandler skips the
            // request unless workspace.semanticTokens.refreshSupport is true.
            options.WithCapability(new SemanticTokensWorkspaceCapability { RefreshSupport = true });

            // Declare dynamic registration for text sync, as Visual Studio and vscode-languageclient
            // both do. Without it OmniSharp's server fills textDocumentSync statically for every
            // client, which would hide a missing static entry (as Visual Studio needs) from the specs.
            options.WithCapability(new TextSynchronizationCapability { DynamicRegistration = true, DidSave = true });

            // Opt-in only (defaults to false) so every other spec keeps negotiating
            // the legacy WorkspaceEdit.Changes shape unchanged — only scenarios that explicitly
            // start the harness this way exercise RenameHandler's annotated DocumentChanges path.
            if (supportsChangeAnnotations)
            {
                options.WithCapability(new WorkspaceEditCapability
                {
                    DocumentChanges = true,
                    ChangeAnnotationSupport = new WorkspaceEditSupportCapabilitiesChangeAnnotationSupport()
                });
            }

            // Sink for the server-initiated refresh request.
            options.OnRequest(WorkspaceNames.SemanticTokensRefresh, (CancellationToken _) =>
            {
                RecordRefresh();
                return Task.CompletedTask;
            });

            // Sink for the VS-only server-push notification carrying encoded tokens.
            options.OnNotification("reqnroll/semanticTokens", (JToken p) =>
            {
                var uri = p["uri"]?.Value<string>() ?? string.Empty;
                var count = (p["data"] as JArray)?.Count / 5 ?? 0;
                int? startLine = p["startLine"]?.Type == JTokenType.Integer ? p["startLine"]!.Value<int>() : null;
                int? endLine = p["endLine"]?.Type == JTokenType.Integer ? p["endLine"]!.Value<int>() : null;
                RecordPush(uri, count, startLine, endLine);
                return Task.CompletedTask;
            });

            // Sink for the server's messages for the IDE's Reqnroll output pane.
            options.OnNotification("reqnroll/logMessage", (JToken p) =>
            {
                RecordReqnrollLogMessage(
                    p["type"]?.Value<int>() ?? 0,
                    p["message"]?.Value<string>() ?? string.Empty);
                return Task.CompletedTask;
            });

            // Sink for the server's request to put text on the IDE clipboard.
            options.OnNotification("reqnroll/copyToClipboard", (JToken p) =>
            {
                RecordClipboardText(p["text"]?.Value<string>() ?? string.Empty);
                return Task.CompletedTask;
            });

            // Sink for the server's report that the workspace contains a project that uses Reqnroll.
            // It has no params, so the handler takes none.
            options.OnNotification("reqnroll/reqnrollProjectDetected", () =>
            {
                Interlocked.Increment(ref _projectDetectedCount);
                return Task.CompletedTask;
            });

            // Sink for the server's telemetry events, recorded by name only.
            options.OnNotification("telemetry/event", (JToken p) =>
            {
                lock (_telemetryLock)
                    _telemetryEventNames.Add(p["eventName"]?.Value<string>() ?? string.Empty);
                return Task.CompletedTask;
            });

            // Sink for textDocument/publishDiagnostics (F3 parse errors, F4 undefined/ambiguous
            // steps). Server-initiated notification; nothing is sent back.
            options.OnPublishDiagnostics(RecordDiagnostics);

            // Sink for workspace/applyEdit (F13 — Comment/Uncomment).
            // LSP defines this as a server-initiated request (not notification) — client must respond.
            options.OnRequest<ApplyWorkspaceEditParams, ApplyWorkspaceEditResponse>(
                "workspace/applyEdit",
                async (p, _) =>
                {
                    RecordApplyEdit(p);
                    if (_applyEditHold is { } hold)
                        await hold.WaitAsync().ConfigureAwait(false);
                    return new ApplyWorkspaceEditResponse { Applied = true };
                });
        }).ConfigureAwait(false);

        _server = await serverTask.ConfigureAwait(false);
    }

    private void RecordRefresh()
    {
        lock (_refreshLock)
        {
            _refreshCount++;
            var prev = _refreshSignal;
            _refreshSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(_refreshCount);
        }
    }

    private void RecordPush(string uri, int tokenCount, int? startLine, int? endLine)
    {
        lock (_pushLock)
        {
            _pushes.Add((uri, tokenCount, startLine, endLine));
            var prev = _pushSignal;
            _pushSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(_pushes.Count);
        }
    }

    private void RecordApplyEdit(ApplyWorkspaceEditParams p)
    {
        lock (_applyEditLock)
        {
            _lastApplyEdit = p;
            var prev = _applyEditSignal;
            _applyEditSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(1);
        }
    }

    private void RecordDiagnostics(PublishDiagnosticsParams p)
    {
        lock (_diagnosticsLock)
        {
            _diagnostics[p.Uri.ToString()] = p;
            _diagnosticsPublishCounts[p.Uri.ToString()] = _diagnosticsPublishCounts.GetValueOrDefault(p.Uri.ToString()) + 1;
            var prev = _diagnosticsSignal;
            _diagnosticsSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(_diagnostics.Count);
        }
    }

    /// <summary>
    /// Waits until the latest published diagnostics for <paramref name="uri"/> satisfy
    /// <paramref name="predicate"/>, or the timeout elapses. The predicate is given null while
    /// nothing has been published for the URI yet, so a caller can wait for the first push
    /// (<c>p =&gt; p is not null</c>) or for a particular diagnostic within it.
    /// <para>
    /// Polling is required rather than a single await: diagnostics reach the client through the
    /// asynchronous match-cache pipeline (tagger → MatchCacheChangedNotification →
    /// DiagnosticsPublishHandler), and the set for a URI is republished whenever bindings change,
    /// so the first push is not necessarily the settled one.
    /// </para>
    /// </summary>
    public async Task<bool> WaitForDiagnosticsAsync(
        DocumentUri uri,
        Func<PublishDiagnosticsParams?, bool> predicate,
        int timeoutMs = 5000)
    {
        var key = uri.ToString();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task<int> wait;
            lock (_diagnosticsLock)
            {
                _diagnostics.TryGetValue(key, out var current);
                if (predicate(current)) return true;
                wait = _diagnosticsSignal.Task;
            }
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return false;
            var completed = await Task.WhenAny(wait, Task.Delay(remaining)).ConfigureAwait(false);
            if (completed != wait)
            {
                lock (_diagnosticsLock)
                {
                    _diagnostics.TryGetValue(key, out var current);
                    return predicate(current);
                }
            }
        }
    }

    /// <summary>
    /// Waits until no further <c>publishDiagnostics</c> notification has arrived for any URI for
    /// <paramref name="quietMs"/>, or the timeout elapses; returns true if it went quiet.
    /// <para>
    /// Needed for any assertion about the <em>absence</em> of a diagnostic. The pipeline
    /// republishes as bindings change, and intermediate states are genuinely observable on the
    /// wire — a step can be briefly reported undefined while a registry update is still
    /// propagating. Asserting on the first set that arrives would turn that flicker into a
    /// failure and read as a lost binding, so absence is only ever asserted once the stream has
    /// settled.
    /// </para>
    /// </summary>
    public async Task<bool> WaitForDiagnosticsQuiescenceAsync(int quietMs = 750, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Task<int> wait;
            lock (_diagnosticsLock) wait = _diagnosticsSignal.Task;

            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            var quiet = Math.Min(quietMs, Math.Max(0, remaining));
            var completed = await Task.WhenAny(wait, Task.Delay(quiet)).ConfigureAwait(false);

            // The quiet window elapsed with no new publish — the stream has settled.
            if (completed != wait)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Waits until a <c>reqnroll/semanticTokens</c> push whose URI satisfies <paramref name="uriMatch"/>
    /// has been received, or the timeout elapses. Returns true if one arrived.
    /// </summary>
    public async Task<bool> WaitForPushAsync(Func<string, bool> uriMatch, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task<int> wait;
            lock (_pushLock)
            {
                if (_pushes.Any(p => uriMatch(p.Uri))) return true;
                wait = _pushSignal.Task;
            }
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return false;
            var completed = await Task.WhenAny(wait, Task.Delay(remaining)).ConfigureAwait(false);
            if (completed != wait)
            {
                lock (_pushLock) return _pushes.Any(p => uriMatch(p.Uri));
            }
        }
    }

    /// <summary>
    /// Waits until at least <paramref name="minCount"/> <c>reqnroll/semanticTokens</c> pushes whose URI satisfies
    /// <paramref name="uriMatch"/> have been received, or the timeout elapses. Returns true if that many arrived.
    /// </summary>
    public async Task<bool> WaitForPushCountAsync(Func<string, bool> uriMatch, int minCount, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task<int> wait;
            lock (_pushLock)
            {
                if (_pushes.Count(p => uriMatch(p.Uri)) >= minCount) return true;
                wait = _pushSignal.Task;
            }
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return false;
            var completed = await Task.WhenAny(wait, Task.Delay(remaining)).ConfigureAwait(false);
            if (completed != wait)
            {
                lock (_pushLock) return _pushes.Count(p => uriMatch(p.Uri)) >= minCount;
            }
        }
    }

    /// <summary>
    /// Waits until at least <paramref name="minCount"/> refresh requests have been received,
    /// or the timeout elapses.  Returns true if the threshold was reached.
    /// </summary>
    public async Task<bool> WaitForRefreshAsync(int minCount = 1, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            Task<int> wait;
            lock (_refreshLock)
            {
                if (_refreshCount >= minCount) return true;
                wait = _refreshSignal.Task;
            }
            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0) return false;
            var completed = await Task.WhenAny(wait, Task.Delay(remaining)).ConfigureAwait(false);
            if (completed != wait) return RefreshCount >= minCount;
        }
    }

    /// <summary>
    /// Waits until no further <c>workspace/semanticTokens/refresh</c> request has arrived for
    /// <paramref name="quietMs"/>, or the timeout elapses; returns true if it went quiet. Use
    /// before asserting on <see cref="RefreshCount"/>: the refresh is debounced, so a count read
    /// while the window is still open measures how fast the assertion ran, not how well the
    /// server coalesced.
    /// </summary>
    public async Task<bool> WaitForRefreshQuiescenceAsync(int quietMs = 1500, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Task<int> wait;
            lock (_refreshLock) wait = _refreshSignal.Task;

            var remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            var quiet = Math.Min(quietMs, Math.Max(0, remaining));
            var completed = await Task.WhenAny(wait, Task.Delay(quiet)).ConfigureAwait(false);

            if (completed != wait)
                return true;
        }
        return false;
    }

    public ValueTask DisposeAsync()
    {
        try { (_client as IDisposable)?.Dispose(); } catch { }
        try { _server?.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }
}
