using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Performance;
namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Handles <see cref="MatchCacheChangedNotification"/> by asking the client to refresh the "N step
/// usages" code lens rendered over C# step-definition methods, so a <c>.feature</c> file edit that
/// changes a step's usage count is reflected without the user switching away from and back to the
/// <c>.cs</c> editor.
/// </summary>
/// <remarks>
/// A binding-registry change requests its own refresh through <see cref="BindingRegistryChangedHandler"/>.
/// This handler covers the other case: a <c>.feature</c> file's own edits, and the rewrite of a closed
/// file's matches, change usage counts just as much. Without a refresh the displayed count stays stale
/// until something else recomputes it, although clicking the lens still reruns <c>findStepUsages</c>.
/// Like <see cref="SemanticTokensRefreshHandler"/> and <see cref="InlayHintRefreshHandler"/>, it
/// debounces bursts of notifications into a single refresh through the shared
/// <see cref="IRefreshDebouncer"/> singleton. An instance field would not work: MediatR constructs a new
/// handler instance per notification (see <see cref="IRefreshDebouncer"/>'s remarks), so each
/// notification would schedule its own refresh.
/// </remarks>
public class CodeLensRefreshHandler :
    INotificationHandler<MatchCacheChangedNotification>,
    INotificationHandler<ClosedFileMatchCacheChangedNotification>
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(500);

    // Visual Studio blanks every lens in the file while it fetches them again, so a refresh after each pause in typing
    // makes the lenses flicker out for as long as someone keeps editing. Waiting for a longer pause keeps them on
    // screen until the edits stop.
    private static readonly TimeSpan CustomRefreshDebounceDelay = TimeSpan.FromSeconds(2);
    private const string DebounceKey = nameof(CodeLensRefreshHandler);

    private TimeSpan RefreshDelay => _clientIde.Behaviours.UsesCustomCodeLensRefresh ? CustomRefreshDebounceDelay : DebounceDelay;

    private readonly ILanguageServerFacade _languageServer;
    private readonly ClientIdeContext _clientIde;
    private readonly IIdeSupportLogger _logger;
    private readonly IOperationDurationRecorder _recorder;
    private readonly IRefreshDebouncer _debouncer;

    /// <summary>Initializes a new instance of the <see cref="CodeLensRefreshHandler"/> class.</summary>
    public CodeLensRefreshHandler(
        ILanguageServerFacade languageServer,
        ClientIdeContext clientIde,
        IIdeSupportLogger logger,
        IRefreshDebouncer debouncer,
        IOperationDurationRecorder? recorder = null)
    {
        _languageServer = languageServer;
        _clientIde = clientIde;
        _logger = logger;
        _debouncer = debouncer;
        _recorder = recorder ?? NullOperationDurationRecorder.Instance;
    }

    /// <summary>Handles an internal <see cref="MatchCacheChangedNotification"/> by debouncing and requesting a code lens refresh.</summary>
    public Task Handle(MatchCacheChangedNotification notification, CancellationToken cancellationToken)
    {
        _logger.LogVerbose($"MatchCacheChanged: scheduling code lens refresh for {notification.Uri} v{notification.Version}");

        _debouncer.Schedule(DebounceKey, RefreshDelay, SendRefreshAsync);
        return Task.CompletedTask;
    }

    /// <summary>Handles an internal <see cref="ClosedFileMatchCacheChangedNotification"/> the same way: a closed file's usages changed, so the lenses over the step definitions it uses are stale.</summary>
    public Task Handle(ClosedFileMatchCacheChangedNotification notification, CancellationToken cancellationToken)
    {
        _logger.LogVerbose($"ClosedFileMatchCacheChanged: scheduling code lens refresh for {notification.Uri}");

        _debouncer.Schedule(DebounceKey, RefreshDelay, SendRefreshAsync);
        return Task.CompletedTask;
    }

    private async Task SendRefreshAsync(CancellationToken cancellationToken)
    {
        using var _perf = _recorder.Measure(LspStandardMethodNames.WorkspaceCodeLensRefresh);
        await CodeLensRefreshRequester
            .RequestRefreshAsync(
                _languageServer, _clientIde, _logger, projectName: string.Empty, isFullReplacement: false,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}
