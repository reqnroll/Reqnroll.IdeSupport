using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Performance;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.Common.Lsp;
using Reqnroll.IdeSupport.LSP.Core.Ide;

namespace Reqnroll.IdeSupport.LSP.Server.Features.CodeLens;

/// <summary>
/// Handles the standard <c>textDocument/codeLens</c> request for hook-binding methods in `.cs`
/// files (hook-match-count CodeLens). Returns one lens per hook-binding attribute
/// showing how many project scenarios its scope matches (e.g. "3 scenarios matched"), the inverse
/// of the hook-match CodeLens on `.feature` lines (<see cref="HookCodeLensHandler"/>). Clicking a lens invokes the client's
/// <c>reqnroll.goToMatchingScenarios</c> command at that attribute's exact position.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the `.cs`-vs-`.feature` split with <see cref="HookCodeLensHandler"/> (where each handler owns a whole file type
/// exclusively), this handler must **coexist** with <see cref="StepCodeLensHandler"/> on the same
/// `.cs` file: a single `[Binding]` class routinely mixes step-binding and hook-binding methods.
/// Both handlers are combined in the same <c>textDocument/codeLens</c> response — see the
/// registration in <c>LanguageServerOptionsExtensions</c> — filtering by which registry
/// collection (<see cref="ProjectBindingRegistry.Hooks"/> vs <c>StepDefinitions</c>) a binding's
/// source file matches, not by file extension.
/// </para>
/// <para>
/// <see cref="HookType.BeforeTestRun"/>/<see cref="HookType.AfterTestRun"/> hooks are skipped
/// entirely (no lens) — see <see cref="HookScenarioMatching.IsScenarioCountable"/>. A hook with
/// zero matching scenarios still renders ("0 scenarios matched") rather than being suppressed,
/// deliberately diverging from the "skip empty" convention of the `.feature` hook lens: a hook matching nothing is likely
/// a bug (dead code, a typo'd tag expression), so it's the most actionable case, not the least.
/// </para>
/// <para>
/// An unscoped hook (no <c>[Scope]</c> at all) matches every scenario in the project — a count
/// here would be technically correct but unbounded and uninformative, so the lens shows the
/// static label "all scenarios" instead and skips the corpus walk entirely. The
/// click action is unaffected: <c>reqnroll/findMatchingScenarios</c> still resolves and returns
/// the full scenario list on demand.
/// </para>
/// <para>
/// For a scoped hook the corpus walk can instead be deferred to <c>codeLens/resolve</c>
/// (<see cref="ResolveAsync"/>), but only for clients on the opt-in allowlist behind
/// <see cref="IdeBehaviours.SupportsCodeLensResolve"/>. That allowlist is empty today, so every
/// shipped client (VS Code, Rider, Visual Studio) gets fully-computed lenses eagerly — none of
/// them issue <c>codeLens/resolve</c>, and a lens returned without a <c>Command</c> simply never
/// renders for them. See the allowlist's note in <c>IdeBehavioursResolver</c> for the evidence and for
/// what a client must implement before being added.
/// </para>
/// </remarks>
public sealed class HookMatchCountCodeLensHandler
{
    private readonly IBindingMatchService          _matchService;
    private readonly ILspWorkspaceScopeManager     _scopeManager;
    private readonly IProjectBindingRegistryLookup _registryLookup;
    private readonly IIdeSupportLogger               _logger;
    private readonly IOperationDurationRecorder    _recorder;
    private readonly ClientIdeContext              _clientIde;

    /// <summary>Initializes a new instance of the <see cref="HookMatchCountCodeLensHandler"/> class.</summary>
    public HookMatchCountCodeLensHandler(
        IBindingMatchService          matchService,
        ILspWorkspaceScopeManager     scopeManager,
        IProjectBindingRegistryLookup registryLookup,
        ClientIdeContext              clientIde,
        IIdeSupportLogger               logger,
        IOperationDurationRecorder?   recorder = null)
    {
        _matchService   = matchService;
        _scopeManager   = scopeManager;
        _registryLookup = registryLookup;
        _clientIde      = clientIde;
        _logger         = logger;
        _recorder       = recorder ?? NullOperationDurationRecorder.Instance;
    }

    /// <summary>
    /// Handles a <c>textDocument/codeLens</c> request.
    /// Returns one lens per scenario-countable hook-binding attribute in the requested `.cs` file.
    /// Returns an empty array for non-.cs files or when the file has no discovered hook bindings.
    /// </summary>
    public Task<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens[]> HandleAsync(
        CodeLensParams request, CancellationToken cancellationToken)
    {
        var uri = request.TextDocument.Uri;

        if (!IsCSharp(uri))
        {
            _logger.LogVerbose($"HookMatchCountCodeLensHandler: ignoring non-.cs URI {uri}");
            return Task.FromResult(Empty);
        }

        // Measured only past the file-type guard; see HookCodeLensHandler.
        using var _perf = _recorder.Measure(LspStandardMethodNames.TextDocumentCodeLens, uri);

        var filePath = uri.GetFileSystemPath();
        if (string.IsNullOrEmpty(filePath))
            return Task.FromResult(Empty);

        var registry = _registryLookup.GetRegistryForUri(uri);
        if (ReferenceEquals(registry, ProjectBindingRegistry.Invalid) || registry.Hooks.Length == 0)
        {
            _logger.LogVerbose($"HookMatchCountCodeLensHandler: no registry or no hooks for {uri}");
            return Task.FromResult(Empty);
        }

        var owners = _scopeManager.ResolveOwners(uri);
        IReadOnlyCollection<ProjectOwner>? projectFilter = owners.Count > 0
            ? owners.Select(p => new ProjectOwner(p.ProjectFullName, p.TargetFrameworkMoniker))
                    .ToArray()
            : null;

        // Computed once per request, not once per hook: HookScenarioMatching walks the full
        // project scenario corpus, and a "Hooks.cs" file can have many hook methods. Lazy because
        // a resolve-capable client defers every scoped hook (below) -- when a file has only
        // deferred hooks and/or unscoped ("all scenarios") hooks, this walk should never run.
        var matchSets = new Lazy<List<FeatureBindingMatchSet>>(() => _matchService.GetAll(projectFilter).ToList());

        var lenses = new List<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens>();
        var seen = new HashSet<(int line, int col)>();

        // Defer the scoped-hook corpus walk to codeLens/resolve ONLY for clients on the opt-in
        // allowlist in IdeBehavioursResolver (IdeBehaviours.SupportsCodeLensResolve) -- that set is empty today, so
        // every shipped client (VS Code, Rider, Visual Studio) takes the eager path below. None of
        // them issue codeLens/resolve, and a deferred lens simply never renders for them
        // (see the allowlist note for the evidence).
        var deferToResolve = _clientIde.Behaviours.SupportsCodeLensResolve;

        foreach (var hook in registry.Hooks)
        {
            if (!hook.IsValid) continue;
            if (!HookScenarioMatching.IsScenarioCountable(hook.HookType)) continue;

            var src = hook.Implementation?.SourceLocation;
            if (src is null || string.IsNullOrEmpty(src.SourceFile)) continue;
            if (!IsSameFile(src.SourceFile, filePath)) continue;

            var attrKey = (src.SourceFileLine, src.SourceFileColumn);
            if (!seen.Add(attrKey)) continue;

            // LSP positions are 0-based; SourceFileLine/SourceFileColumn are 1-based.
            var line = src.SourceFileLine   - 1;
            var col  = src.SourceFileColumn - 1;
            var range = new LspRange(new Position(line, col), new Position(line, col));

            // Unscoped hooks (no [Scope] at all) match every scenario in the project: skip the
            // corpus walk and show a static label rather than an unbounded, uninformative count.
            // No reason to ever defer this case -- there's nothing expensive to defer.
            if (hook.Scope is null)
            {
                lenses.Add(BuildResolvedLens(range, uri, line, col, title: "all scenarios"));
                continue;
            }

            if (deferToResolve)
            {
                lenses.Add(new global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens
                {
                    Range = range,
                    Data = new JObject
                    {
                        ["kind"]         = "hookMatchCount",
                        ["uri"]          = uri.ToString(),
                        ["sourceFile"]   = src.SourceFile,
                        ["sourceLine"]   = src.SourceFileLine,
                        ["sourceColumn"] = src.SourceFileColumn,
                    }
                });
                continue;
            }

            var scenarios = HookScenarioMatching.ResolveMatchingScenarios(matchSets.Value, hook);
            var count = scenarios.Count;
            lenses.Add(BuildResolvedLens(range, uri, line, col,
                title: count == 1 ? "1 scenario matched" : $"{count} scenarios matched"));
        }

        _logger.LogVerbose($"HookMatchCountCodeLensHandler: {lenses.Count} lens(es) for {uri}");
        return Task.FromResult(lenses.ToArray());
    }

    /// <summary>
    /// Resolves a placeholder lens created above (allowlisted resolve-capable clients only — see
    /// <see cref="IdeBehaviours.SupportsCodeLensResolve"/>, scoped-hook deferred path) into its
    /// final <c>Command</c> — backs <c>codeLens/resolve</c>. Falls back to the
    /// non-actionable "0 scenarios matched" lens if the hook can no longer be located.
    /// </summary>
    public Task<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens> ResolveAsync(
        global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens lens, CancellationToken cancellationToken)
    {
        var data = lens.Data as JObject;
        var uriStr     = data?["uri"]?.Value<string>();
        var sourceFile = data?["sourceFile"]?.Value<string>();
        var sourceLine = data?["sourceLine"]?.Value<int?>();
        var sourceCol  = data?["sourceColumn"]?.Value<int?>();

        if (uriStr is null || sourceFile is null || sourceLine is null || sourceCol is null)
            return Task.FromResult(WithNoMatchingScenarios(lens));

        var uri = DocumentUri.Parse(uriStr);
        var registry = _registryLookup.GetRegistryForUri(uri);
        if (ReferenceEquals(registry, ProjectBindingRegistry.Invalid))
            return Task.FromResult(WithNoMatchingScenarios(lens));

        var hook = registry.Hooks.FirstOrDefault(h =>
            h.Implementation?.SourceLocation is { } loc
            && IsSameFile(loc.SourceFile, sourceFile)
            && loc.SourceFileLine == sourceLine.Value
            && loc.SourceFileColumn == sourceCol.Value);
        if (hook is null)
            return Task.FromResult(WithNoMatchingScenarios(lens));

        var owners = _scopeManager.ResolveOwners(uri);
        IReadOnlyCollection<ProjectOwner>? projectFilter = owners.Count > 0
            ? owners.Select(p => new ProjectOwner(p.ProjectFullName, p.TargetFrameworkMoniker)).ToArray()
            : null;
        var matchSets = _matchService.GetAll(projectFilter).ToList();
        var scenarios = HookScenarioMatching.ResolveMatchingScenarios(matchSets, hook);
        var count = scenarios.Count;

        return Task.FromResult(BuildResolvedLens(lens.Range, uri, lens.Range.Start.Line, lens.Range.Start.Character,
            count == 1 ? "1 scenario matched" : $"{count} scenarios matched"));
    }

    private static global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens BuildResolvedLens(
        LspRange range, DocumentUri uri, int line, int col, string title) =>
        new()
        {
            Range = range,
            Command = new Command { Title = title, Name = "reqnroll.goToMatchingScenarios", Arguments = new JArray(uri.ToString(), line, col) }
        };

    /// <summary>
    /// The non-actionable fallback lens used when <see cref="ResolveAsync"/> cannot trust the
    /// lens's <c>Data</c> (missing/malformed) or can no longer find the hook it described. It
    /// mirrors <c>StepCodeLensHandler.WithZeroUsages</c>: a "nothing to do" command name with
    /// <c>Arguments = null</c>, never <c>reqnroll.goToMatchingScenarios</c> pointed at a
    /// fabricated URI (which is what an earlier version did — a client-clickable command carrying
    /// <c>file:///unknown</c>).
    /// <para>
    /// <c>reqnroll.noMatchingScenarios</c> is a sentinel with no arguments, the hook counterpart
    /// of <c>reqnroll.noStepUsages</c>. It is unreachable while
    /// <see cref="IdeBehaviours.SupportsCodeLensResolve"/> is false for every client; a client
    /// adding itself to that allowlist should register it as a no-op (one line, exactly as VS
    /// Code's <c>extension.ts</c> registers <c>reqnroll.noStepUsages</c>).
    /// </para>
    /// </summary>
    private static global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens WithNoMatchingScenarios(
        global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens lens) =>
        new()
        {
            Range = lens.Range,
            Command = new Command { Title = "0 scenarios matched", Name = "reqnroll.noMatchingScenarios", Arguments = null }
        };

    private static readonly global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens[] Empty =
        Array.Empty<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens>();

    private static bool IsCSharp(DocumentUri uri) =>
        uri.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameFile(string a, string b) => PathUtils.IsSamePath(a, b);
}
