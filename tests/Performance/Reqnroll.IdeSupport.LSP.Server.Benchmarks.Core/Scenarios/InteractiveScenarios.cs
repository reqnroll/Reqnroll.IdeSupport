#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Harness;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Latency;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace Reqnroll.IdeSupport.LSP.Server.Benchmarks.Scenarios;

/// <summary>
/// The interactive round-trip performance scenarios, measured end-to-end over the real LSP transport.
/// Each scenario warms the server, then collects per-invocation latency samples cycling across
/// multiple corpus documents (so the numbers reflect the corpus, not one hot file).
/// </summary>
public sealed class InteractiveScenarios
{
    private readonly BenchmarkLspHarness _harness;
    private readonly IReadOnlyList<OpenFeature> _features;
    private readonly int _warmup;
    private readonly int _measured;

    public InteractiveScenarios(
        BenchmarkLspHarness harness, IReadOnlyList<OpenFeature> features, int warmup, int measured)
    {
        _harness = harness;
        _features = features;
        _warmup = warmup;
        _measured = measured;
    }

    /// <summary>Opens <paramref name="count"/> corpus feature files and waits for them to parse.</summary>
    public static async Task<IReadOnlyList<OpenFeature>> OpenFeaturesAsync(
        BenchmarkLspHarness harness, string corpusRoot, int count)
    {
        var paths = Directory
            .EnumerateFiles(Path.Combine(corpusRoot, "Features"), "*.feature", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Take(count)
            .ToArray();

        var opened = new List<OpenFeature>();
        foreach (var path in paths)
        {
            var text = File.ReadAllText(path);
            var uri = DocumentUri.FromFileSystemPath(path);
            harness.OpenFeature(uri, 1, text);
            opened.Add(new OpenFeature(uri, text));
        }

        // Wait until at least the first file yields semantic tokens (server parses asynchronously).
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var tokens = await harness.RequestAsync<SemanticTokens?>(
                "textDocument/semanticTokens/full",
                new SemanticTokensParams { TextDocument = new TextDocumentIdentifier { Uri = opened[0].Uri } })
                .ConfigureAwait(false);
            if (tokens is { Data.Length: > 0 }) break;
            await Task.Delay(50).ConfigureAwait(false);
        }

        return opened;
    }

    public async Task<LatencySummary> SemanticTokensAsync()
        => await RunAsync(PerfTargets.SemanticTokensFull.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.TimeRequestAsync<SemanticTokens?>(
                "textDocument/semanticTokens/full",
                new SemanticTokensParams { TextDocument = new TextDocumentIdentifier { Uri = f.Uri } })
                .ConfigureAwait(false);
        }).ConfigureAwait(false);

    public Task<LatencySummary> KeywordCompletionAsync()
        => CompletionAsync(PerfTargets.CompletionKeyword.Operation, keyword: true);

    public Task<LatencySummary> StepCompletionAsync()
        => CompletionAsync(PerfTargets.CompletionStep.Operation, keyword: false);

    private async Task<LatencySummary> CompletionAsync(string operation, bool keyword)
        => await RunAsync(operation, async i =>
        {
            var f = _features[i % _features.Count];
            // Keyword completion fires at the start of a scenario-body line; step completion fires
            // partway through a step's text. Both target a step line in the first scenario.
            var (line, character) = keyword ? f.KeywordPosition : f.StepPosition;
            await _harness.RequestAsync<CompletionList?>(
                "textDocument/completion",
                new CompletionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = f.Uri },
                    Position = new Position(line, character),
                }).ConfigureAwait(false);
        }).ConfigureAwait(false);

    public async Task<LatencySummary> DefinitionAsync()
        => await RunAsync(PerfTargets.DefinitionCacheHit.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestAsync<LocationOrLocationLinks?>(
                "textDocument/definition",
                new DefinitionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = f.Uri },
                    Position = new Position(line, character),
                }).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/findStepDefinitions</c> at the same bound step position as
    /// <see cref="DefinitionAsync"/> — same lookup, so the two numbers are directly comparable;
    /// the difference is the per-binding detail (method parsing, identifier lookup) this adds.
    /// </summary>
    public async Task<LatencySummary> FindStepDefinitionsAsync()
        => await RunAsync(PerfTargets.FindStepDefinitions.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestFindStepDefinitionsAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Semantic tokens delta pull. The server doesn't maintain real delta state (see
    /// <c>SemanticTokensHandler</c> — it always returns the full token set wrapped in a
    /// <c>SemanticTokensFullOrDelta</c>), but this still exercises the delta wire shape and the
    /// handler's own dispatch/serialization cost, which the plain "full" scenario never reaches.
    /// A <c>previousResultId</c> is fetched once per feature outside the timed window (an untimed
    /// setup step, not part of what's measured).
    /// </summary>
    public async Task<LatencySummary> SemanticTokensDeltaAsync()
    {
        var resultIds = new string[_features.Count];
        for (var i = 0; i < _features.Count; i++)
        {
            var full = await _harness.RequestSemanticTokensAsync(_features[i].Uri).ConfigureAwait(false);
            resultIds[i] = full?.ResultId ?? "";
        }

        return await RunAsync(PerfTargets.SemanticTokensDelta.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestSemanticTokensDeltaAsync(f.Uri, resultIds[i % _features.Count])
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>textDocument/prepareRename</c> at a bound step position — the validity check that fires
    /// before a client shows the rename box (F16).
    /// </summary>
    public async Task<LatencySummary> PrepareRenameAsync()
        => await RunAsync(PerfTargets.StepPrepareRename.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestPrepareRenameAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/renameTargets</c> at a bound step position — the picker candidates request that
    /// precedes rename when the cursor position resolves to more than one renameable attribute (F16).
    /// </summary>
    public async Task<LatencySummary> RenameTargetsAsync()
        => await RunAsync(PerfTargets.RenameTargets.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestRenameTargetsAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    // ── Document structure (F9/F10) ─────────────────────────────────────────────
    // Both fire on every keystroke burst alongside semantic tokens/completion (see
    // SessionScenario), so they get an isolated P95 measurement here in addition to the
    // incidental load from the session suite's contention.

    public async Task<LatencySummary> DocumentSymbolAsync()
        => await RunAsync(PerfTargets.DocumentSymbol.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestDocumentSymbolAsync(f.Uri).ConfigureAwait(false);
        }).ConfigureAwait(false);

    public async Task<LatencySummary> FoldingRangeAsync()
        => await RunAsync(PerfTargets.FoldingRange.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestFoldingRangeAsync(f.Uri).ConfigureAwait(false);
        }).ConfigureAwait(false);

    // ── References / go-to (F5/F17) ─────────────────────────────────────────────

    public async Task<LatencySummary> FindStepUsagesAsync()
        => await RunAsync(PerfTargets.FindStepUsages.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestFindStepUsagesAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    public async Task<LatencySummary> StepReferencesAsync()
        => await RunAsync(PerfTargets.StepReferences.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestStepReferencesAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/findHooks</c> from the first scenario's step position — that scenario carries
    /// the corpus's <c>@hookscope</c> tag (see <c>CorpusGenerator.BuildFeature</c>), so this exercises
    /// a real, populated hook match (the global + tag-scoped hooks from <c>CorpusGenerator.BuildBindings</c>),
    /// not just protocol-boundary dispatch cost against an empty result.
    /// </summary>
    public async Task<LatencySummary> FindHooksAsync()
        => await RunAsync(PerfTargets.FindHooks.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.StepPosition;
            await _harness.RequestFindHooksAsync(f.Uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/resolveTestTargets</c> at the first scenario's own range — the
    /// Run CodeLens bridge's per-target resolution call, now backing VS's per-line data point, VS
    /// Code's lazy <c>resolveCodeLens</c>, and (via <c>RunTestTargetCache</c>) Rider's identity-keyed
    /// per-scenario cache, instead of a whole-file walk. Field-instrumented, and measured in isolation here.
    /// </summary>
    public async Task<LatencySummary> ResolveTestTargetsAsync()
        => await RunAsync(PerfTargets.ResolveTestTargets.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestResolveTestTargetsAsync(f.Uri, f.FirstScenarioRange).ConfigureAwait(false);
        }).ConfigureAwait(false);

    // ── Test outcomes ────────────────────────────────────────
    // The Run CodeLens bridge's outcome lookup, on the same LSP transport every other interactive
    // target is measured on. The store is seeded once (see TestOutcomeScenarios.SeedAsync) before
    // these run, and every one of the three lookups below is a distinct cost shape, which is why
    // each gets its own label: a hit stats the container, sorts rows and builds the DTO; a miss
    // returns early without touching the filesystem; the bare label is the aggregate the server
    // actually emits, kept so field and synthetic labels line up 1:1.

    /// <summary>
    /// <c>reqnroll/testOutcomes/getOutcome</c> for a method the store knows — the container stat,
    /// row sort and DTO build the handler does beyond a dictionary lookup.
    /// </summary>
    public async Task<LatencySummary> GetTestOutcomeFoundAsync(SeededTestOutcome seed)
        => await RunAsync(PerfTargets.GetTestOutcomeFound.Operation, async _ =>
        {
            await _harness.RequestGetTestOutcomeAsync(seed.AssemblyPath, seed.TypeFullName, seed.MethodName)
                .ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/testOutcomes/getOutcome</c> for a method no run has reported — the dictionary miss
    /// a freshly opened file's lenses mostly take, and the cheapest path through the handler.
    /// </summary>
    public async Task<LatencySummary> GetTestOutcomeNotFoundAsync()
        => await RunAsync(PerfTargets.GetTestOutcomeNotFound.Operation, async _ =>
        {
            await _harness.RequestGetTestOutcomeAsync(
                TestOutcomeScenarios.UnseededAssemblyPath,
                TestOutcomeScenarios.UnseededTypeFullName,
                TestOutcomeScenarios.UnseededMethodName).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// The bare <c>reqnroll/testOutcomes/getOutcome</c> label — the aggregate a real lens set produces
    /// (hits and misses mixed, and it is the label the handler's own
    /// <c>IOperationDurationRecorder.Measure</c> emits, so the two line up). Alternates hit and miss
    /// so the aggregate is a genuine blend rather than a duplicate of either variant above.
    /// </summary>
    public async Task<LatencySummary> GetTestOutcomeAsync(SeededTestOutcome seed)
        => await RunAsync(PerfTargets.GetTestOutcome.Operation, async i =>
        {
            if (i % 2 == 0)
                await _harness.RequestGetTestOutcomeAsync(seed.AssemblyPath, seed.TypeFullName, seed.MethodName)
                    .ConfigureAwait(false);
            else
                await _harness.RequestGetTestOutcomeAsync(
                    TestOutcomeScenarios.UnseededAssemblyPath,
                    TestOutcomeScenarios.UnseededTypeFullName,
                    TestOutcomeScenarios.UnseededMethodName).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>reqnroll/testOutcomes/registerRun</c>, the request the IDE's runsettings-injection service
    /// makes once per Test Explorer execution request. The <b>first</b> call is what binds the loopback
    /// listener and starts its accept loop, and VS blocks a synchronous VSTest callback on this round
    /// trip — so that first-call cost is measured on its own and printed, and only the steady-state
    /// GUID mint is recorded against the target (mixing the two would hide a socket bind inside a
    /// percentile).
    /// </summary>
    public async Task<LatencySummary> RegisterTestRunAsync()
    {
        var firstCallStart = Stopwatch.GetTimestamp();
        var first = await _harness.RequestRegisterTestRunAsync().ConfigureAwait(false);
        var firstCallMs = Stopwatch.GetElapsedTime(firstCallStart).TotalMilliseconds;
        Console.WriteLine($"  [testOutcomes/registerRun] first call (loopback bind + accept loop): {firstCallMs:F1} ms " +
                          $"(success={first?.Success ?? false}, endpoint={first?.Endpoint ?? "—"})");

        return await RunAsync(PerfTargets.RegisterTestRun.Operation, async _ =>
        {
            await _harness.RequestRegisterTestRunAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // ── Code lens (F18), inlay hints (F23), code actions (F6) ───────────────────

    public async Task<LatencySummary> InlayHintAsync()
        => await RunAsync(PerfTargets.InlayHint.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestInlayHintAsync(f.Uri, f.FirstScenarioRange).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>textDocument/codeAction</c> at the corpus's one deliberately-undefined step per scenario
    /// (see <c>CorpusGenerator.BuildFeature</c>) — the F6 quick-fix scaffold target.
    /// </summary>
    public async Task<LatencySummary> CodeActionAsync()
        => await RunAsync(PerfTargets.CodeAction.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestCodeActionAsync(f.Uri, f.UndefinedStepRange).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>textDocument/codeLens</c> on the corpus's .cs binding source file — measures
    /// <c>StepCodeLensHandler</c>'s step-usage-count lens specifically (the combined response also
    /// carries <c>HookMatchCountCodeLensHandler</c>'s lenses on the same file; see
    /// <see cref="HookMatchCountCodeLensAsync"/> for that one measured in isolation).
    /// Opens the file once (untimed settle) then measures the lens request in isolation.
    /// </summary>
    public async Task<LatencySummary> StepCodeLensAsync(string corpusRoot)
    {
        var csPath = Path.Combine(corpusRoot, "Bindings", "CorpusSteps.cs");
        var uri = DocumentUri.FromFileSystemPath(csPath);
        _harness.OpenCSharp(uri, 1, File.ReadAllText(csPath));
        await Task.Delay(200).ConfigureAwait(false);

        return await RunAsync(PerfTargets.StepCodeLens.Operation, async _ =>
        {
            await _harness.RequestCodeLensAsync(uri).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>textDocument/codeLens</c> on a corpus <c>.feature</c> file (<c>HookCodeLensHandler</c>)
    /// — the hook-match-count lenses above <c>Feature:</c>/<c>Scenario:</c> lines.
    /// The corpus's global (unscoped) and <c>@hookscope</c>-tagged hooks (see
    /// <c>CorpusGenerator.BuildBindings</c>/<c>BuildFeature</c>) give every feature file's first
    /// scenario a real, non-empty lens set to measure against.
    /// </summary>
    public async Task<LatencySummary> FeatureHookCodeLensAsync()
        => await RunAsync(PerfTargets.FeatureHookCodeLens.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestCodeLensAsync(f.Uri).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>textDocument/codeLens</c> on the corpus's .cs binding source file — measures
    /// <c>HookMatchCountCodeLensHandler</c>'s scenario-match-count lenses specifically (the reverse direction of
    /// <see cref="FeatureHookCodeLensAsync"/>: from a hook-binding method to the scenarios its scope matches). The combined <c>textDocument/codeLens</c> response also
    /// carries <see cref="StepCodeLensAsync"/>'s lenses on the same file, but both requests exercise
    /// the identical wire round-trip and dispatch cost — this scenario isolates the operation label.
    /// </summary>
    public async Task<LatencySummary> HookMatchCountCodeLensAsync(string corpusRoot)
    {
        var csPath = Path.Combine(corpusRoot, "Bindings", "CorpusSteps.cs");
        var uri = DocumentUri.FromFileSystemPath(csPath);
        _harness.OpenCSharp(uri, 1, File.ReadAllText(csPath));
        await Task.Delay(200).ConfigureAwait(false);

        return await RunAsync(PerfTargets.HookMatchCountCodeLens.Operation, async _ =>
        {
            await _harness.RequestCodeLensAsync(uri).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>reqnroll/findMatchingScenarios</c> — clicking a
    /// <see cref="HookMatchCountCodeLensAsync"/> lens. The click position is read back from a real
    /// lens's own <c>Command.Arguments</c> (an untimed setup step, same precedent as
    /// <see cref="SemanticTokensDeltaAsync"/>'s <c>previousResultId</c> fetch), so the measured
    /// request round-trips the exact position a real client would send rather than a guessed one.
    /// </summary>
    public async Task<LatencySummary> FindMatchingScenariosAsync(string corpusRoot)
    {
        var csPath = Path.Combine(corpusRoot, "Bindings", "CorpusSteps.cs");
        var uri = DocumentUri.FromFileSystemPath(csPath);
        _harness.OpenCSharp(uri, 1, File.ReadAllText(csPath));
        await Task.Delay(200).ConfigureAwait(false);

        var lenses = await _harness.RequestCodeLensAsync(uri).ConfigureAwait(false);
        var hookLens = (lenses ?? Array.Empty<global::OmniSharp.Extensions.LanguageServer.Protocol.Models.CodeLens>())
            .FirstOrDefault(l => l.Command?.Name == "reqnroll.goToMatchingScenarios");
        var args = (JArray?)hookLens?.Command?.Arguments;
        var line = args is { Count: > 1 } ? (int)args[1]! : 0;
        var character = args is { Count: > 2 } ? (int)args[2]! : 0;

        return await RunAsync(PerfTargets.FindMatchingScenarios.Operation, async _ =>
        {
            await _harness.RequestFindMatchingScenariosAsync(uri, line, character).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // ── Formatting (F11/F12) ─────────────────────────────────────────────────────

    public async Task<LatencySummary> DocumentFormattingAsync()
        => await RunAsync(PerfTargets.DocumentFormatting.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestDocumentFormattingAsync(f.Uri).ConfigureAwait(false);
        }).ConfigureAwait(false);

    public async Task<LatencySummary> RangeFormattingAsync()
        => await RunAsync(PerfTargets.RangeFormatting.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            await _harness.RequestRangeFormattingAsync(f.Uri, f.FirstScenarioRange).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// <c>textDocument/onTypeFormatting</c> triggered by "|" at the end of one of the corpus's
    /// Examples table rows — the only "|"-delimited lines in the generated corpus (see
    /// <c>CorpusGenerator.BuildFeature</c>'s Scenario Outline block).
    /// </summary>
    public async Task<LatencySummary> OnTypeFormattingAsync()
        => await RunAsync(PerfTargets.OnTypeFormatting.Operation, async i =>
        {
            var f = _features[i % _features.Count];
            var (line, character) = f.ExamplesRowEndPosition;
            await _harness.RequestOnTypeFormattingAsync(f.Uri, line, character, "|").ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// Measures the diagnostics push: edit a feature so that its diagnostics change and time from the
    /// didChange to the publishDiagnostics for that URI.
    /// </summary>
    /// <remarks>
    /// The server does not push a diagnostic set identical to the one it last pushed for a document, so
    /// an edit that leaves diagnostics as they were (a comment, say) never produces a push to time. Each
    /// edit therefore adds a scenario with a step no binding matches, or removes it again, which adds or
    /// removes one diagnostic whether or not the corpus bindings are loaded.
    /// </remarks>
    public async Task<LatencySummary> DiagnosticsPushAsync()
    {
        var recorder = new LatencyRecorder(PerfTargets.PublishDiagnostics.Operation);
        var version = 2;
        var probed = new HashSet<DocumentUri>();

        for (var i = 0; i < _warmup + _measured; i++)
        {
            var f = _features[i % _features.Count];
            // Add the probe scenario if the document lacks it, otherwise remove it.
            var addProbe = probed.Add(f.Uri);
            if (!addProbe) probed.Remove(f.Uri);
            var edited = addProbe
                ? f.Text + "\n  Scenario: Diagnostics probe\n    When diagnostics probe step occurs\n"
                : f.Text;
            var start = Stopwatch.GetTimestamp();
            _harness.ChangeFeature(f.Uri, version++, edited);
            var ms = await _harness.WaitForDiagnosticsAsync(f.Uri, start).ConfigureAwait(false);
            if (i >= _warmup && ms is not null) recorder.Add(ms.Value);
        }

        return recorder.Summarize();
    }

    /// <summary>
    /// Diagnostics push for a <c>.cs</c> binding's structural validation:
    /// toggles a binding method between a valid <c>void</c> body and an invalid <c>async void</c> one
    /// (<c>StepDefinitionFileParser.GetStructuralError</c>'s "must not be async void" rule) and times
    /// from the edit to <c>publishDiagnostics</c> for that <c>.cs</c> URI. Mirrors
    /// <see cref="DiagnosticsPushAsync"/>'s "trigger, then wait for the push" shape, but for the
    /// binding-file diagnostics path; the sibling scenario only ever edits <c>.feature</c> documents.
    /// </summary>
    public async Task<LatencySummary> CSharpDiagnosticsPushAsync(string corpusRoot)
    {
        var csUri = DocumentUri.FromFileSystemPath(
            Path.Combine(corpusRoot, "Bindings", "BenchmarkCSharpDiagnosticsPush.cs"));
        var recorder = new LatencyRecorder(PerfTargets.CSharpDiagnosticsPush.Operation);

        _harness.OpenCSharp(csUri, 1, StructuralBindingSource(asyncVoid: false));
        await Task.Delay(200).ConfigureAwait(false); // let the initial (valid) open settle

        var version = 2;
        var invalid = true;
        for (var i = 0; i < _warmup + _measured; i++)
        {
            var start = Stopwatch.GetTimestamp();
            _harness.ChangeCSharp(csUri, version++, StructuralBindingSource(asyncVoid: invalid));
            invalid = !invalid;
            var ms = await _harness.WaitForDiagnosticsAsync(csUri, start).ConfigureAwait(false);
            if (i >= _warmup && ms is not null) recorder.Add(ms.Value);
        }

        return recorder.Summarize();
    }

    private static string StructuralBindingSource(bool asyncVoid) => $$"""
        using Reqnroll;

        namespace Benchmark.CSharpDiagnosticsPush;

        [Binding]
        public class DiagnosticsPushProbe
        {
            [When(@"diagnostics push probe step")]
            public {{(asyncVoid ? "async void" : "void")}} Probe() { }
        }
        """;

    private async Task<LatencySummary> RunAsync(string operation, Func<int, Task> invoke)
    {
        var recorder = new LatencyRecorder(operation);
        for (var i = 0; i < _warmup; i++) await invoke(i).ConfigureAwait(false);
        for (var i = 0; i < _measured; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await invoke(i).ConfigureAwait(false);
            recorder.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        return recorder.Summarize();
    }
}

/// <summary>An opened corpus feature plus precomputed cursor positions for the scenarios.</summary>
public sealed record OpenFeature(DocumentUri Uri, string Text)
{
    // The generated corpus places the first scenario's first step ("Given precondition 0 is met")
    // a few lines in. Find the first "Given " line to anchor step/keyword positions robustly.
    private (int Line, int Col)? _firstStep;

    private (int Line, int Col) FirstStep()
    {
        if (_firstStep is { } cached) return cached;
        var lines = Text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Given ", StringComparison.Ordinal))
            {
                var indent = lines[i].Length - trimmed.Length;
                _firstStep = (i, indent);
                return _firstStep.Value;
            }
        }
        _firstStep = (0, 0);
        return _firstStep.Value;
    }

    /// <summary>Start of the step keyword (for F7 keyword completion).</summary>
    public (int Line, int Character) KeywordPosition
    {
        get { var (l, c) = FirstStep(); return (l, c); }
    }

    /// <summary>Partway into the step text (for F8 step completion / definition).</summary>
    public (int Line, int Character) StepPosition
    {
        get { var (l, c) = FirstStep(); return (l, c + "Given prec".Length); }
    }

    /// <summary>
    /// The literal text after "Given " on the first step's line (e.g. <c>"precondition 0 is
    /// met"</c>) — for a scenario that needs to build a rename <c>newName</c> which reconciles
    /// cleanly against a parameterized binding. <see cref="NewNameReconciler"/> diffs the edited
    /// text against this original to tell wording changes from parameter-value changes; inserting
    /// new wording <i>before</i> the parameter (as in <c>"precondition renamed 0 is met"</c>)
    /// confuses that diff into rejecting the edit as a parameter-value change. Appending after the
    /// original text in full avoids the ambiguity entirely.
    /// </summary>
    public string FirstStepExpression
    {
        get
        {
            var (l, _) = FirstStep();
            var line = Text.Replace("\r\n", "\n").Split('\n')[l].TrimStart();
            return line.StartsWith("Given ", StringComparison.Ordinal) ? line["Given ".Length..] : line;
        }
    }

    /// <summary>
    /// A rename <c>newName</c> that reconciles cleanly against the corpus's regex binding: the
    /// original text with <paramref name="label"/> and a letter for <paramref name="rep"/> appended
    /// as plain words. No parentheses — in a regex binding they read as an extra capture group,
    /// which the server rejects as a parameter-count mismatch — and no digits that could be taken
    /// for a parameter value.
    /// </summary>
    public string RenameNameWithSuffix(string label, int rep) =>
        $"{FirstStepExpression} {label} {(char)('a' + rep % 26)}";

    /// <summary>A small range spanning the first scenario's step block (for range formatting / inlay hints).</summary>
    public Range FirstScenarioRange
    {
        get { var (l, _) = FirstStep(); return new Range(new Position(l, 0), new Position(l + 6, 0)); }
    }

    // The corpus's one deliberately-undefined step per scenario, "When undefined step {f}-{s} occurs"
    // (see CorpusGenerator.BuildFeature) — the F6 code-action / scaffold anchor.
    private (int Line, int Col)? _undefinedStep;

    private (int Line, int Col) UndefinedStep()
    {
        if (_undefinedStep is { } cached) return cached;
        var lines = Text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            const string prefix = "When undefined step ";
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                var indent = lines[i].Length - trimmed.Length;
                _undefinedStep = (i, indent);
                return _undefinedStep.Value;
            }
        }
        _undefinedStep = (0, 0);
        return _undefinedStep.Value;
    }

    /// <summary>Partway into the undefined step's text (for F6 code actions).</summary>
    public (int Line, int Character) UndefinedStepPosition
    {
        get { var (l, c) = UndefinedStep(); return (l, c + "When undef".Length); }
    }

    /// <summary>The whole undefined-step line (for the F6 code-action request range).</summary>
    public Range UndefinedStepRange
    {
        get { var (l, _) = UndefinedStep(); return new Range(new Position(l, 0), new Position(l + 1, 0)); }
    }

    // The corpus's Scenario Outline "Examples:" table (see CorpusGenerator.BuildFeature) — the only
    // "|"-delimited lines in the generated corpus, used as the F12 on-type-formatting trigger anchor.
    private (int Line, int EndCol)? _examplesRow;

    private (int Line, int EndCol) ExamplesRow()
    {
        if (_examplesRow is { } cached) return cached;
        var lines = Text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length > 1 && trimmed.StartsWith("|", StringComparison.Ordinal) &&
                trimmed.EndsWith("|", StringComparison.Ordinal))
            {
                _examplesRow = (i, lines[i].Length);
                return _examplesRow.Value;
            }
        }
        _examplesRow = (0, 0);
        return _examplesRow.Value;
    }

    /// <summary>End of an Examples table row, as if "|" was just typed there (for F12 on-type formatting).</summary>
    public (int Line, int Character) ExamplesRowEndPosition
    {
        get { var (l, c) = ExamplesRow(); return (l, c); }
    }
}
