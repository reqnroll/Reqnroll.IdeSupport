using Microsoft.Extensions.DependencyInjection;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Configuration.EditorConfig;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Core.Commenting;
using Reqnroll.IdeSupport.LSP.Core.Completions;
using Reqnroll.IdeSupport.LSP.Core.Completions.Matching;
using Reqnroll.IdeSupport.LSP.Core.Diagnostics;
using Reqnroll.IdeSupport.LSP.Core.DocumentOutline;
using Reqnroll.IdeSupport.LSP.Core.FindUnusedStepDefinitions;
using Reqnroll.IdeSupport.LSP.Core.Folding;
using Reqnroll.IdeSupport.LSP.Core.Formatting;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.InlayHints;


using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.CSharp;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Rename;
using Reqnroll.IdeSupport.LSP.Core.Scaffolding;
using Reqnroll.IdeSupport.LSP.Core.TestOutcomes;
using Reqnroll.IdeSupport.LSP.Core.TestTargets;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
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
using Reqnroll.IdeSupport.LSP.Server.Concurrency;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Features.TextSync;
using Reqnroll.IdeSupport.LSP.Server.Logging;
using Reqnroll.IdeSupport.LSP.Server.Parsing;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Tracing;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Telemetry.FeatureUsage;

namespace Reqnroll.IdeSupport.LSP.Server.Hosting;

/// <summary>
/// Extension methods for configuring the Dependency Injection container for the Reqnroll LSP Server.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers core infrastructure and cross-cutting services. <paramref name="serverSessionId"/> is stamped as
    /// <c>SessionId</c> on every server event; <see langword="null"/> means a random one.
    /// </summary>
    public static IServiceCollection AddReqnrollLspCoreServices(this IServiceCollection services, string? clientIde,
        TraceLevel logLevel = TraceLevel.Warning, InitializeTrace initialTrace = InitializeTrace.Off,
        string? clientSessionId = null, string? serverSessionId = null)
    {
        return services
            .AddSingleton(new ClientIdeContext(clientIde, logLevel, clientSessionId))
            .AddSingleton<IIdeSupportLogger, LspIdeSupportLogger>()
            // Do NOT also register ILoggerFactory/ILogger<> here: Program.ConfigureServer's
            // options.ConfigureLogging(...) already establishes the real Microsoft.Extensions.Logging
            // pipeline (SetMinimumLevel, AddLanguageProtocolLogging, ProtocolLoggerProvider) in this
            // same IServiceCollection, before this method runs. A later AddSingleton<ILoggerFactory>
            // here would win the last-registration-wins resolution and silently replace it — which
            // makes OmniSharp-internal ILogger<T> messages leak
            // into the app-level "server" log file gated by --log-level instead of their own
            // "protocol" file gated by the independent --protocol-log-level. Any new code that wants
            // ILogger<T> gets the correctly-configured one for free from that existing pipeline.
            .AddSingleton<IIdeScope, LspIdeScope>()
            // Same singleton instance as IIdeScope.FileSystem, exposed directly so services that
            // only need file-system access don't have to depend on the broader IIdeScope contract.
            .AddSingleton<IFileSystemForIDE>(sp => sp.GetRequiredService<IIdeScope>().FileSystem)
            // Telemetry: emit telemetry/event notifications, optionally mirrored to a local JSONL
            // debug log (REQNROLL_TELEMETRY_DEBUG_LOG). The decorator wraps the real emitter; when
            // the debug log is unconfigured the sink is a no-op and it simply forwards.
            .AddSingleton<ITelemetryDebugLog>(_ => TelemetryDebugLog.FromEnvironment())
            .AddSingleton<LspTelemetryService>()
            // Outermost decorator stamps the canonical client identity so the debug-log
            // mirror below records exactly what is transmitted, identity included.
            .AddSingleton<ILspTelemetryService>(sp => new IdentityStampingLspTelemetryService(
                new FileLoggingLspTelemetryService(
                    sp.GetRequiredService<LspTelemetryService>(),
                    sp.GetRequiredService<ITelemetryDebugLog>()),
                sp.GetRequiredService<ClientIdeContext>(),
                serverSessionId))
            // ITelemetryService is the VS-host-lifecycle contract; LspErrorTelemetryService only
            // meaningfully implements MonitorError (forwarded to ILspTelemetryService as an "Error.UnhandledException"
            // telemetry/event) — every other member is a no-op (VS/host-UI-only concerns the server
            // has no equivalent of). A NullLspTelemetryService here would silently
            // drop LSP.Core exceptions (e.g. Gherkin parse errors).
            .AddSingleton<ITelemetryService>(sp => new LspErrorTelemetryService(
                sp.GetRequiredService<ILspTelemetryService>()))
            // IErrorTelemetryService is the actual LSP.Core-facing contract (IdeSupportGherkinParser,
            // IdeSupportTagParser, CompletionContextResolver depend on this narrow interface, not the
            // full ITelemetryService above) — same singleton, resolved via interface inheritance.
            .AddSingleton<IErrorTelemetryService>(sp => sp.GetRequiredService<ITelemetryService>())
            .AddSingleton<IEditorConfigOptionsProvider>(sp =>
                new FileSystemEditorConfigOptionsProvider(sp.GetRequiredService<IIdeScope>().FileSystem))
            // Performance Verification, Layer 4: field instrumentation. The recorder writes
            // PERF lines to the log and emits sampled PerfSample telemetry (default 5%;
            // REQNROLL_PERF_TELEMETRY_SAMPLE overrides the rate, 0 disables). Singleton so the sampler's RNG is shared across handlers.
            .AddSingleton<IPerformanceTelemetrySampler>(sp => PerformanceTelemetrySampler.FromEnvironment(logger: sp.GetRequiredService<IIdeSupportLogger>()))
            // Feature-usage counting: in-memory counters incremented by the recorder
            // below for a closed set of discrete commands, drained and emitted periodically by
            // FeatureUsageFlushService instead of per-invocation telemetry. Singleton so counts
            // accumulate across the whole session.
            .AddSingleton<IFeatureUsageCounters, FeatureUsageCounters>()
            .AddSingleton<IFeatureUsageFlushService>(sp => new FeatureUsageFlushService(
                sp.GetRequiredService<IFeatureUsageCounters>(),
                sp.GetRequiredService<IIdeSupportLogger>(),
                sp.GetRequiredService<ILspTelemetryService>(),
                FeatureUsageFlushService.ResolveIntervalFromEnvironment()))
            // Server lifecycle telemetry: ServerSessionStarted after the handshake,
            // best-effort Server.Session.Ended at shutdown. Singleton so the session clock spans the process.
            .AddSingleton(sp => new ServerSessionTelemetry(
                sp.GetRequiredService<ILspTelemetryService>(),
                sp.GetRequiredService<ClientIdeContext>(),
                sp.GetRequiredService<IIdeSupportLogger>()))
            // F41: tracks the LSP `trace` level (--trace / InitializeParams.Trace / $/setTrace) and
            // issues $/logTrace notifications. Singleton so the level set by $/setTrace is visible
            // to every consumer (currently OperationDurationRecorder's PERF lines).
            .AddSingleton<ITraceService>(sp => new TraceService(
                sp.GetRequiredService<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>(),
                initialTrace))
            .AddSingleton<IOperationDurationRecorder>(sp => new OperationDurationRecorder(
                sp.GetRequiredService<IIdeSupportLogger>(),
                sp.GetRequiredService<ILspTelemetryService>(),
                sp.GetRequiredService<IPerformanceTelemetrySampler>(),
                sp.GetRequiredService<ITraceService>(),
                sp.GetRequiredService<IFeatureUsageCounters>()));
    }

    /// <summary>
    /// Registers project system, workspace, and binding discovery services.
    /// </summary>
    public static IServiceCollection AddReqnrollProjectSystem(this IServiceCollection services)
    {
        return services
            .AddSingleton<ILspWorkspaceScopeManager, LspWorkspaceScopeManager>()
            // BindingRegistryProviderRouter creates and owns one ConnectorBindingRegistryProvider
            // per project and routes binding-registry lookups to the correct per-project instance
            // via IProjectBindingRegistryLookup.GetRegistryForUri. Registries are NOT merged —
            // each feature file is resolved against only its own project's bindings.
            // Messages for the user's Reqnroll output pane in the IDE (reqnroll/logMessage).
            .AddSingleton<IClientOutputLog, ClientOutputLog>()
            // Sends reqnroll/reqnrollProjectDetected once the first project that uses Reqnroll is
            // seen; clients hold their non-error telemetry until then.
            .AddSingleton<ReqnrollProjectPresenceNotifier>()
            // Decides per project whether Project.Opened and the Roslyn Project.Discovery.Executed
            // may be sent, and sends Project.Opened when a project first counts as Reqnroll.
            .AddSingleton<IProjectTelemetryRelevance, ProjectTelemetryRelevance>()
            .AddSingleton<BindingRegistryProviderRouter>()
            .AddSingleton<IProjectBindingRegistryLookup>(sp => sp.GetRequiredService<BindingRegistryProviderRouter>())
            // Per-project tag index feeding tag completion: tags in use across the
            // owning project's feature files, kept current from open buffers + disk, cached per
            // file and re-validated on access (no event wiring needed).
            .AddSingleton<IFeatureTagIndex, FeatureTagIndex>()
            // Roslyn/C# source-level binding discovery for .cs edits.
            .AddSingleton<ICSharpBindingDiscoveryService, CSharpBindingDiscoveryService>()
            // Scenario -> generated-test-method mapping layer (Test-Runner-Integration-Design ("Mapping layer")).
            .AddSingleton<IScenarioTestTargetResolver, ScenarioTestTargetResolver>()
            .AddSingleton<IIdeSupportTagParser, IdeSupportTagParser>()
            // Debounces the closed-feature-file rescan triggered by an incremental Roslyn patch
            // whose binding expressions actually changed (BindingRegistryChangedHandler).
            .AddSingleton<IFeatureRescanDebouncer, FeatureRescanDebouncer>()
            // Debounces MatchCacheChangedNotification-driven client refreshes (code lens, semantic
            // tokens, inlay hints). Must be a singleton, unlike the MediatR handlers that use it —
            // see IRefreshDebouncer's remarks for why a transient handler's own instance field
            // can't debounce anything.
            .AddSingleton<IRefreshDebouncer, RefreshDebouncer>()
            // Per-document rate limit for the outputs Visual Studio processes on its UI thread (diagnostics and
            // token pushes). A singleton for the same reason as the debouncer above.
            .AddSingleton<IOutputThrottle, OutputThrottle>()
            // Keeps one refresh request of each kind outstanding at most, so a slow client is not buried under them.
            .AddSingleton<IRefreshGate, RefreshGate>()
            // Gets didOpen/didChange's own reparse off the shared Serial dispatch lane while
            // preserving correctness for pull handlers with no refresh capability —
            // see IParseCoordinator's remarks. Singleton for the same reason as
            // IRefreshDebouncer above: the per-URI pending-work state must outlive any single
            // transient handler instance.
            .AddSingleton<IParseCoordinator, ParseCoordinator>();
    }

    /// <summary>
    /// Registers editor services, parsing, and shared caching components.
    /// </summary>
    public static IServiceCollection AddReqnrollEditorServices(this IServiceCollection services)
    {
        return services
            .AddSingleton<IDocumentBufferService, DocumentBufferService>()
            .AddSingleton<ICSharpFileTextCache, CSharpFileTextCache>()
            // Shared cache of parsed C# syntax trees, keyed by file path — avoids
            // re-parsing the same unchanged file (e.g. a generated <feature>.feature.cs code-behind,
            // or a step-definition file with several attributes on one method) once per caller within
            // the same logical operation. Consumed by ScenarioTestTargetResolver and
            // CSharpAttributeLiteralResolver.
            .AddSingleton<ICSharpSyntaxTreeCache, CSharpSyntaxTreeCache>()
            // BindingMatchService holds the per-document match cache; it must be a singleton
            // so the cache survives across requests and is shared by the tagger (writer) and
            // the Go to Definition / diagnostics consumers (readers).
            .AddSingleton<IBindingMatchService, BindingMatchService>()
            // Per-document and per-project input generations: record which text and which
            // configuration derived state was built from. Singletons because a generation must
            // outlive the document's open lifetime and be shared by every handler that bumps it.
            .AddSingleton<IDocumentGenerations, DocumentGenerations>()
            .AddSingleton<IProjectConfigGenerations, ProjectConfigGenerations>()
            .AddSingleton<IGherkinDocumentTaggerService, GherkinDocumentTaggerService>()
            .AddSingleton<IFeatureDocumentReparser, FeatureDocumentReparser>()
            // Stateless: the state it depends on (rescan debouncer, parse coordinator) lives in
            // singletons, so it shares the notification handlers' transient lifetime.
            .AddTransient<IProjectFeatureFileReconciler, ProjectFeatureFileReconciler>()
            .AddSingleton<ISemanticTokensService, SemanticTokensService>()
            // The baseline each push is diffed against must outlive the transient push handler.
            .AddSingleton<IPushedSemanticTokens, PushedSemanticTokens>()
            .AddSingleton<IDiagnosticsAggregator, DiagnosticsAggregator>()
            .AddSingleton<IPublishedDiagnosticsCache, PublishedDiagnosticsCache>()
            .AddSingleton<ICSharpDiagnosticsAggregator, CSharpDiagnosticsAggregator>()
            .AddSingleton<ICSharpDiagnosticsPublisher, CSharpDiagnosticsPublisher>()
            .AddSingleton<IFoldingRangeService, FoldingRangeService>()
            .AddSingleton<ICommentToggleService, CommentToggleService>()
            .AddSingleton<IInlayHintService, InlayHintService>()
            .AddSingleton<IGherkinDocumentFormatter, GherkinDocumentFormatter>();
    }

    /// <summary>
    /// Registers OmniSharp LSP protocol handlers as singletons.
    /// 
    /// NOTE: MediatR notification handlers (e.g., SemanticTokensRefreshHandler, DiagnosticsPublishHandler) 
    /// are auto-discovered and registered as transients by the AddMediatR call in ConfigureServer. 
    /// DO NOT add explicit AddSingleton&lt;INotificationHandler&lt;T&gt;&gt; registrations here, as it will 
    /// cause MediatR to dispatch every notification to two handler instances (the transient from the 
    /// scan and the singleton from the explicit call). 
    /// 
    /// The handlers listed below ARE registered explicitly as singletons because OmniSharp resolves 
    /// them from the root DryIoc container (not from a per-request scope), and they hold injected 
    /// ILanguageServer references that must live for the server's lifetime.
    /// </summary>
    public static IServiceCollection AddReqnrollLspHandlers(this IServiceCollection services)
    {
        return services
            .AddSingleton<TextDocumentSyncHandler>()
            .AddSingleton<WorkspaceFoldersHandler>()
            .AddSingleton<WatchedFilesHandler>()
            .AddSingleton<SemanticTokensHandler>()
            .AddSingleton<ReferencesHandler>()
            .AddSingleton<FindStepUsagesHandler>()
            .AddSingleton<ICompletionContextResolver, CompletionContextResolver>()
            .AddSingleton<ICompletionService, CompletionService>()
            .AddSingleton<ICompletionMatcher, ReturnAllCompletionMatcher>()
            .AddSingleton<DefinitionHandler>()
            .AddSingleton<FindHooksHandler>()
            .AddSingleton<FindStepDefinitionsHandler>()
            .AddSingleton<FindMatchingScenariosHandler>()
            .AddSingleton<ResolveTestTargetsHandler>()
            .AddSingleton<ResolveContainerTestTargetsHandler>()
            .AddSingleton<StepCodeLensHandler>()
            .AddSingleton<HookCodeLensHandler>()
            .AddSingleton<HookMatchCountCodeLensHandler>()
            .AddSingleton<CodeLensResolveHandler>()
            .AddSingleton<CompletionHandler>()
            .AddSingleton<CompletionAcceptedHandler>()
            .AddSingleton<IStepScaffoldService, StepScaffoldService>()
            .AddSingleton<CodeActionHandler>()
            .AddSingleton<IFindUnusedStepDefinitionsService, FindUnusedStepDefinitionsService>()
            .AddSingleton<FindUnusedStepDefinitionsHandler>()
            .AddSingleton<DocumentActivatedHandler>()
            .AddSingleton<FormattingHandler>()
            .AddSingleton<IDocumentSymbolService, DocumentSymbolService>()
            .AddSingleton<DocumentSymbolHandler>()
            .AddSingleton<FoldingRangeHandler>()
            .AddSingleton<DocumentLinkHandler>()
            .AddSingleton<CommentToggleHandler>()
            .AddSingleton<DefineStepsTriggeredHandler>()
            .AddSingleton<CopyStepDefinitionsHandler>()
            .AddSingleton<InsertKeywordTriggeredHandler>()
            .AddSingleton<RenameHandler>()
            .AddSingleton<RenameSessionManager>()
            .AddSingleton<RenameBindingResolver>()
            .AddSingleton<CSharpAttributeLiteralResolver>()
            .AddSingleton<RenameTargetsHandler>()
            .AddSingleton<InlayHintHandler>()
            .AddSingleton<SetTraceNotificationHandler>()
            // LSP-server outcome pipeline: persistence and the store are singletons so the same
            // instance backs every request; the listener is a singleton so its TCP port and
            // subscribed store.Changed handler are created exactly once and live for the server's
            // lifetime, not per-request.
            .AddSingleton<TestOutcomePersistence>()
            .AddSingleton<TestOutcomeSessionBreadcrumb>()
            .AddSingleton<TestOutcomeStore>()
            .AddSingleton<TestOutcomeTcpListener>()
            .AddSingleton<RegisterTestRunHandler>()
            .AddSingleton<GetTestOutcomeHandler>();
    }
}
