using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Server;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeActions;
using Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;
using Reqnroll.IdeSupport.LSP.Server.Features.Commenting;
using Reqnroll.IdeSupport.LSP.Server.Features.Completions;
using Reqnroll.IdeSupport.LSP.Server.Features.Definition;
using Reqnroll.IdeSupport.LSP.Server.Features.DocumentActivated;
using Reqnroll.IdeSupport.LSP.Server.Features.DocumentOutline;
using Reqnroll.IdeSupport.LSP.Server.Features.FindUnusedStepDefinitions;
using Reqnroll.IdeSupport.LSP.Server.Features.DocumentLinks;
using Reqnroll.IdeSupport.LSP.Server.Features.Folding;
using Reqnroll.IdeSupport.LSP.Server.Features.Formatting;
using Reqnroll.IdeSupport.LSP.Server.Features.InlayHints;
using Reqnroll.IdeSupport.LSP.Server.Features.References;
using Reqnroll.IdeSupport.LSP.Server.Features.Rename;
using Reqnroll.IdeSupport.LSP.Server.Features.SemanticTokens;
using Reqnroll.IdeSupport.LSP.Server.Features.TestOutcomes;
using Reqnroll.IdeSupport.LSP.Server.Features.TestTargets;
using Reqnroll.IdeSupport.LSP.Server.Features.TextSync;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Tracing;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Hosting;

/// <summary>
/// Extension methods for configuring custom protocol handlers on <see cref="LanguageServerOptions"/>.
/// </summary>
public static class LanguageServerOptionsExtensions
{
    /// <summary>
    /// <see cref="JObject.FromObject(object)"/>'s parameterless overload serializes with
    /// Newtonsoft's global default settings — PascalCase property names, not the lowercase
    /// camelCase every other LSP payload on the wire uses. That silently produced e.g.
    /// <c>"Start"</c>/<c>"Character"</c> instead of <c>"start"</c>/<c>"character"</c> for plain
    /// ranges, tolerated by clients doing case-insensitive property matching — but it breaks
    /// <see cref="RangeOrPlaceholderRange"/>'s union-type discrimination outright: its converter
    /// looks for the exact lowercase keys <c>"range"</c>/<c>"placeholder"</c>/
    /// <c>"defaultBehavior"</c> to tell which variant is present, and silently produces neither
    /// on the read side when the write side used PascalCase.
    /// </summary>
    private static readonly JsonSerializer CamelCaseSerializer = JsonSerializer.Create(
        new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver() });

    /// <summary>
    /// Registers standard OmniSharp handlers. 
    /// </summary>
    public static void AddStandardHandlers(this LanguageServerOptions options)
    {
        options.AddHandler<TextDocumentSyncHandler>()
               .AddHandler<WorkspaceFoldersHandler>()
               .AddHandler<WatchedFilesHandler>()
               .AddHandler<DefinitionHandler>()
               .AddHandler<CompletionHandler>()
               .AddHandler<CompletionAcceptedHandler>()
               .AddHandler<CodeActionHandler>()
               .AddHandler<FormattingHandler>()
               .AddHandler<DocumentSymbolHandler>()
               .AddHandler<CommentToggleHandler>()
               .AddHandler<DefineStepsTriggeredHandler>()
               .AddHandler<CopyStepDefinitionsHandler>()
               .AddHandler<InsertKeywordTriggeredHandler>()
               // F41: standard $/setTrace notification, letting the client change the trace
               // level at runtime.
               .AddHandler<SetTraceNotificationHandler>();
    }

    /// <summary>
    /// Seeds workspace scopes and configures custom Reqnroll protocol routing.
    /// 
    /// Because OmniSharp's LSP parameter types (e.g., ReferenceParams, SemanticTokensParams) 
    /// do not implement MediatR's IRequest, we must use OnRequest/OnNotification delegates 
    /// for custom method routing. This method encapsulates the service resolution in a 
    /// strongly-typed resolver bound during OnInitialized, eliminating nullable IServiceProvider 
    /// captures and null-forgiving operators.
    /// </summary>
    /// <remarks>
    /// The binding must happen in <c>OnInitialized</c>, not <c>OnStarted</c>. OmniSharp releases the
    /// requests it deferred during the handshake as soon as the initialize exchange completes, which
    /// is <i>before</i> <c>LanguageServer.Initialize()</c> goes on to run the <c>OnStarted</c>
    /// delegates. <c>OnInitialized</c> delegates are awaited before that release, so every routed
    /// request is guaranteed to find the resolver (and the seeded workspace folders) in place.
    /// </remarks>
    public static void InitializeCustomProtocolRouting(this LanguageServerOptions options)
    {
        // Encapsulate service resolution to avoid nullable IServiceProvider? anti-pattern
        var resolver = new LspHandlerResolver();

        options.OnInitialized((languageServer, clientSettings, _, _) =>
        {
            resolver.Bind(languageServer.Services);

            var scopeManager = resolver.Get<ILspWorkspaceScopeManager>();
            if (clientSettings.WorkspaceFolders is not null)
            {
                foreach (var folder in clientSettings.WorkspaceFolders)
                {
                    var path = folder.Uri.GetFileSystemPath();
                    if (!string.IsNullOrEmpty(path))
                    {
                        scopeManager.OpenWorkspace(path);
                    }
                }
            }

            return Task.CompletedTask;
        });

        // ── Custom client-to-server notifications (now using MediatR INotification) ─
        //
        // Serial (not the OmniSharp default of Parallel for a manually-routed OnRequest/
        // OnNotification with no JsonRpcHandlerOptions): these three mutate the same
        // ILspWorkspaceScopeManager scope table, and while that table is a ConcurrentDictionary
        // (safe against concurrent corruption), Parallel dispatch makes no guarantee about
        // completion order — a fast projectUnloaded can finish before a slower, earlier-sent
        // projectLoaded for the same project, leaving the scope loaded when the client already
        // thinks it's gone (or the reverse, on a rapid solution reload). Forcing these three
        // onto the Serial lane preserves the client's send order for project lifecycle events,
        // which is worth the shared-FIFO-lane cost here because these fire rarely (project
        // load/unload/file-list changes), unlike the high-frequency per-keystroke handlers this
        // codebase deliberately keeps off that lane (see IParseCoordinator's remarks).
        var serialOptions = new JsonRpcHandlerOptions { RequestProcessType = RequestProcessType.Serial };

        options.OnNotification<ReqnrollProjectLoadedParams>(
            CustomLspMethodNames.ReqnrollProjectLoaded,
            (p, ct) => resolver.Get<ILspWorkspaceScopeManager>().HandleProjectLoadedAsync(p, ct),
            serialOptions);

        options.OnNotification<ReqnrollProjectUnloadedParams>(
            CustomLspMethodNames.ReqnrollProjectUnloaded,
            (p, ct) => resolver.Get<ILspWorkspaceScopeManager>().HandleProjectUnloadedAsync(p, ct),
            serialOptions);

        options.OnNotification<ReqnrollProjectFilesParams>(
            CustomLspMethodNames.ReqnrollProjectFiles,
            (p, ct) => resolver.Get<ILspWorkspaceScopeManager>().HandleProjectFilesAsync(p, ct),
            serialOptions);

        // VS-side tab-activation backstop — forces a fresh binding-match recompute and
        // diagnostics/semantic-tokens republish for a document the client has just detected
        // becoming the active tab, independent of whatever normally triggers that.
        options.OnNotification<DocumentActivatedParams>(
            CustomLspMethodNames.ReqnrollDocumentActivated,
            (p, ct) => resolver.Get<DocumentActivatedHandler>().HandleAsync(p, ct));

        // ── Manual request routing to bypass dynamic registration limitations ─────────
        // semanticTokens/full is an interactive performance target; wrap it (and its delta sibling)
        // through MeasuredAsync(...) so Layer 4 field instrumentation times the manual-route handler
        // at one site. The same helper can wrap the other manual routes below as needed.
        options.OnRequest<SemanticTokensParams, SemanticTokens>(
            LspStandardMethodNames.TextDocumentSemanticTokensFull,
            (request, ct) => MeasuredAsync(resolver, LspStandardMethodNames.TextDocumentSemanticTokensFull,
                request.TextDocument.Uri, () => resolver.Get<SemanticTokensHandler>().HandleAsync(request, ct)));

        options.OnRequest<SemanticTokensDeltaParams, SemanticTokensFullOrDelta>(
            LspStandardMethodNames.TextDocumentSemanticTokensFullDelta,
            (request, ct) => MeasuredAsync(resolver, LspStandardMethodNames.TextDocumentSemanticTokensFullDelta,
                request.TextDocument.Uri, () => resolver.Get<SemanticTokensHandler>().HandleAsync(request, ct)));

        options.OnRequest<SemanticTokensRangeParams, SemanticTokens>(
            LspStandardMethodNames.TextDocumentSemanticTokensRange,
            (request, ct) => MeasuredAsync(resolver, LspStandardMethodNames.TextDocumentSemanticTokensRange,
                request.TextDocument.Uri, () => resolver.Get<SemanticTokensHandler>().HandleAsync(request, ct)));

        options.OnRequest<ReferenceParams, LocationOrLocationLinks>(
            LspStandardMethodNames.TextDocumentReferences,
            (request, ct) => resolver.Get<ReferencesHandler>().HandleAsync(request, ct));

        options.OnRequest<ReferenceParams, FindStepUsagesResponse>(
            CustomLspMethodNames.ReqnrollFindStepUsages,
            (request, ct) => resolver.Get<FindStepUsagesHandler>().HandleAsync(request, ct));

        // Always-hierarchical documentSymbol for the VS extension's own Navigation Bar (Navigation Bar symbol
        // source design, Option B) — distinct from
        // textDocument/documentSymbol, whose shape depends on the
        // real client's declared hierarchicalDocumentSymbolSupport capability. See remarks on
        // DocumentSymbolHandler.HandleHierarchicalAsync.
        options.OnRequest<DocumentSymbolParams, IReadOnlyList<DocumentSymbol>>(
            CustomLspMethodNames.ReqnrollDocumentSymbolHierarchical,
            (request, ct) => resolver.Get<DocumentSymbolHandler>().HandleHierarchicalAsync(request, ct));

        options.OnRequest<FindHooksParams, FindHooksResponse>(
            CustomLspMethodNames.ReqnrollFindHooks,
            (request, ct) => resolver.Get<FindHooksHandler>().HandleAsync(request, ct));

        // Go to Step Definition with per-binding detail for the VS extension's results list:
        // textDocument/definition only carries Locations. Same bindings as DefinitionHandler.
        options.OnRequest<TextDocumentPositionParams, FindStepDefinitionsResponse>(
            CustomLspMethodNames.ReqnrollFindStepDefinitions,
            (request, ct) => resolver.Get<FindStepDefinitionsHandler>().HandleAsync(request, ct));

        options.OnRequest<TextDocumentPositionParams, FindMatchingScenariosResponse>(
            CustomLspMethodNames.ReqnrollFindMatchingScenarios,
            (request, ct) => resolver.Get<FindMatchingScenariosHandler>().HandleAsync(request, ct));

        options.OnRequest<ResolveTestTargetsParams, ResolveTestTargetsResponse>(
            CustomLspMethodNames.ReqnrollResolveTestTargets,
            (request, ct) => resolver.Get<ResolveTestTargetsHandler>().HandleAsync(request, ct));

        options.OnRequest<ResolveContainerTestTargetsParams, ResolveContainerTestTargetsResponse>(
            CustomLspMethodNames.ReqnrollResolveContainerTestTargets,
            (request, ct) => resolver.Get<ResolveContainerTestTargetsHandler>().HandleAsync(request, ct));

        // LSP-server outcome pipeline (VSTest logger → server → every connected IDE): the run
        // registration and outcome lookup are custom requests any IDE's
        // glue component can call the same way.
        options.OnRequest<RegisterTestRunParams, RegisterTestRunResponse>(
            CustomLspMethodNames.ReqnrollTestOutcomesRegisterRun,
            (request, ct) => resolver.Get<RegisterTestRunHandler>().HandleAsync(request, ct));

        options.OnRequest<GetTestOutcomeParams, GetTestOutcomeResponse>(
            CustomLspMethodNames.ReqnrollTestOutcomesGetOutcome,
            (request, ct) => resolver.Get<GetTestOutcomeHandler>().HandleAsync(request, ct));

        // A single manual registration handles textDocument/codeLens for every lens kind:
        // StepCodeLensHandler (.cs step usages), HookCodeLensHandler (.feature hook matches),
        // and HookMatchCountCodeLensHandler (.cs hook-match counts).
        // Each handler returns an empty array for content it doesn't own -- StepCodeLensHandler
        // and HookMatchCountCodeLensHandler both target .cs but filter to disjoint registry
        // collections (StepDefinitions vs Hooks), since a single [Binding] class routinely mixes
        // both kinds of methods in one file -- so concatenating every handler's result is safe
        // and avoids a second competing OnRequest for the same method (see the codeLensHandlers
        // list below: adding a future lens kind only needs a new list entry, not a new branch).
        var codeLensHandlers = new List<Func<CodeLensParams, CancellationToken, Task<CodeLens[]>>>
        {
            (req, ct) => resolver.Get<StepCodeLensHandler>().HandleAsync(req, ct),
            (req, ct) => resolver.Get<HookCodeLensHandler>().HandleAsync(req, ct),
            (req, ct) => resolver.Get<HookMatchCountCodeLensHandler>().HandleAsync(req, ct),
        };
        options.OnRequest<CodeLensParams, CodeLens[]>(
            LspStandardMethodNames.TextDocumentCodeLens,
            async (request, ct) =>
            {
                var results = await Task.WhenAll(codeLensHandlers.Select(h => h(request, ct)));
                return results.SelectMany(r => r).ToArray();
            });

        // codeLens/resolve: dispatches to whichever handler produced the lens, based on the
        // "kind" discriminator embedded in CodeLens.Data (non-VS deferred-resolve path).
        options.OnRequest<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens, global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens>(
            LspStandardMethodNames.CodeLensResolve,
            (lens, ct) => resolver.Get<CodeLensResolveHandler>().ResolveAsync(lens, ct));

        // inlayHint/foldingRange are routed manually (rather than via AddHandler's dynamic
        // registration) so that inlayHintProvider/foldingRangeProvider can be declared
        // statically in the initialize response — see Program.ConfigureServer for why.
        options.OnRequest<InlayHintParams, InlayHintContainer?>(
            LspStandardMethodNames.TextDocumentInlayHint,
            (request, ct) => resolver.Get<InlayHintHandler>().HandleAsync(request, ct));

        options.OnRequest<FoldingRangeRequestParam, Container<FoldingRange>?>(
            LspStandardMethodNames.TextDocumentFoldingRange,
            (request, ct) => resolver.Get<FoldingRangeHandler>().HandleAsync(request, ct));

        options.OnRequest<DocumentLinkParams, DocumentLinkContainer?>(
            LspStandardMethodNames.TextDocumentDocumentLink,
            (request, ct) => resolver.Get<DocumentLinkHandler>().HandleAsync(request, ct));

        options.OnRequest<FindUnusedStepDefinitionsParams, FindUnusedStepDefinitionsResponse>(
            CustomLspMethodNames.ReqnrollFindUnusedStepDefinitions,
            (_, ct) => resolver.Get<FindUnusedStepDefinitionsHandler>().HandleAsync(ct));

        // ── Step Rename refactoring ──────────────────────────────────────────────
        // prepareRename null → null: per the LSP spec, a null prepareRename result means
        // "rename not supported at the given position", and vscode-languageclient handles that
        // quietly. Throwing here instead surfaces the raw exception text as a visible error
        // popup — confusing UX for what should be a silent no-op.
        // rename null → empty WorkspaceEdit: VS Code treats a JSON-RPC error from rename as
        // "Internal Error" (confusing UX); returning an empty edit is a silent no-op fallback.
        // renameTargets null → empty response.
        //
        // Response type is JToken, not LspRange?: OmniSharp's manual OnRequest routing
        // (DelegatingRequestHandler<T, TResponse>.Handle) always calls
        // JToken.FromObject((object)response, ...) with no null-check, so any manual route that
        // completes with a null TResponse throws ArgumentNullException from inside Newtonsoft —
        // regardless of TResponse's declared nullability. Returning JValue.CreateNull() (a
        // non-null JToken that *represents* JSON null) instead of a null reference sidesteps that
        // library bug while still round-tripping as a null prepareRename result on the wire.
        options.OnRequest<PrepareRenameParams, JToken>(
            LspStandardMethodNames.TextDocumentPrepareRename,
            async (request, ct) =>
            {
                var result = await resolver.Get<RenameHandler>().HandlePrepareRenameAsync(request, ct);
                return result != null ? (JToken)JObject.FromObject(result, CamelCaseSerializer) : JValue.CreateNull();
            });

        // Serial — not the OmniSharp default of Parallel for a manually-routed
        // OnRequest. A rename computes one edit spanning several documents at once: it reads the
        // binding registry, the C# live-text cache, and the match caches of every feature file
        // containing a usage. A didChange landing partway through that read yields an edit built
        // from a mix of old and new state — fresh offsets in one file, stale offsets in another.
        // Roslyn's LSP server avoids this with immutable per-request solution snapshots; lacking
        // any snapshot mechanism, the Serial lane is how we get the same guarantee. Affordable for
        // the same reason as the project-lifecycle notifications above: renames are user-driven and
        // rare, unlike the per-keystroke handlers this codebase deliberately keeps off that lane.
        //
        // This also makes the request immune to OmniSharp's global Parallel→Serial ContentModified
        // cancellation — but that is a secondary benefit, not the reason: the rename
        // handler already removes the self-inflicted didOpen that triggered it, by moving the
        // workspace/applyEdit push out of the request. Note that move is a *prerequisite* for this
        // line, not merely a companion: holding this shared lane across a client round-trip would block every other
        // didOpen/didChange and the start of all newly-arriving Parallel requests for its duration.
        options.OnRequest<RenameParams, WorkspaceEdit>(
            LspStandardMethodNames.TextDocumentRename,
            async (request, ct) =>
                await resolver.Get<RenameHandler>().HandleRenameAsync(request, ct)
                ?? new WorkspaceEdit(),
            serialOptions);

        options.OnRequest<RenameTargetsParams, RenameTargetsResponse>(
            CustomLspMethodNames.ReqnrollRenameTargets,
            async (request, ct) =>
                await resolver.Get<RenameTargetsHandler>().HandleRenameTargetsAsync(request, ct)
                ?? new RenameTargetsResponse());

        options.OnNotification<SelectRenameTargetParams>(
            CustomLspMethodNames.ReqnrollSelectRenameTarget,
            (request, ct) => resolver.Get<RenameHandler>().HandleSelectRenameTargetAsync(request, ct));

        options.OnNotification<RenameAppliedParams>(
            CustomLspMethodNames.ReqnrollRenameApplied,
            (request, ct) => resolver.Get<RenameHandler>().HandleRenameAppliedAsync(request, ct));
    }

    /// <summary>
    /// Times a manual-route handler invocation through the Layer 4
    /// <see cref="IOperationDurationRecorder"/>, resolved from the running server's services.
    /// </summary>
    private static async Task<T> MeasuredAsync<T>(
        LspHandlerResolver resolver, string operation, DocumentUri? uri, Func<Task<T>> body)
    {
        using var _ = resolver.Get<IOperationDurationRecorder>().Measure(operation, uri);
        return await body().ConfigureAwait(false);
    }

    /// <summary>
    /// Strongly-typed resolver for LSP handlers, eliminating nullable IServiceProvider captures.
    /// Created unbound because the routing lambdas are registered before the server's services
    /// exist; <see cref="Bind"/> supplies them from the <c>OnInitialized</c> callback.
    /// </summary>
    private sealed class LspHandlerResolver
    {
        private volatile IServiceProvider? _serviceProvider;

        public void Bind(IServiceProvider serviceProvider) => _serviceProvider = serviceProvider;

        public T Get<T>() where T : notnull
        {
            var serviceProvider = _serviceProvider
                ?? throw new InvalidOperationException(
                    "Custom protocol routing was invoked before the language server finished initializing.");
            return serviceProvider.GetRequiredService<T>();
        }
    }
}
