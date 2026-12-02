#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Harness;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Latency;

namespace Reqnroll.IdeSupport.LSP.Server.Benchmarks.Scenarios;

/// <summary>
/// How the server reacts to <c>reqnroll/projectFiles</c>, the client's account of which files belong to
/// a project. A baseline makes the server re-derive every feature file of the project; a delta makes it
/// re-derive the open ones at once and rescan the closed ones after a debounce; a delta that removes a
/// binding file also purges that file's step definitions first.
/// </summary>
/// <remarks>
/// <para>
/// These scenarios run on their own server. Once a baseline has arrived, the membership index alone
/// decides which files belong to the project, so the synthetic <c>.cs</c> files the other batch
/// scenarios open would no longer count as part of it. Sharing the main server would change what those
/// scenarios measure.
/// </para>
/// <para>
/// Only a few corpus features are opened, so a baseline also has closed files to scan, as in a real
/// solution where most feature files are not open.
/// </para>
/// <para>
/// A membership change that leaves every diagnostic as it was publishes no diagnostics (unchanged
/// diagnostics are not pushed again). The feature-file scenarios therefore end on the code lens refresh
/// that every reconcile finishes with. The binding-removal scenario does change a diagnostic, so it ends
/// on that push.
/// </para>
/// </remarks>
public sealed class MembershipScenarios : IAsyncDisposable
{
    private const int OpenFeatureCount = 5;

    private readonly BenchmarkLspHarness _harness;
    private readonly string _corpusRoot;
    private readonly IReadOnlyList<string> _featurePaths;
    private readonly IReadOnlyList<string> _bindingPaths;
    private readonly IReadOnlyList<OpenFeature> _openFeatures;

    private MembershipScenarios(
        BenchmarkLspHarness harness, string corpusRoot, IReadOnlyList<string> featurePaths,
        IReadOnlyList<string> bindingPaths, IReadOnlyList<OpenFeature> openFeatures)
    {
        _harness = harness;
        _corpusRoot = corpusRoot;
        _featurePaths = featurePaths;
        _bindingPaths = bindingPaths;
        _openFeatures = openFeatures;
    }

    /// <summary>
    /// Starts a server for the corpus, opens a few features, announces the corpus project with its built
    /// bindings assembly and waits for binding discovery, then sends the first baseline.
    /// </summary>
    public static async Task<MembershipScenarios> CreateAsync(
        string corpusRoot, string corpusAssemblyPath, bool outOfProcess = false, string? serverExePath = null)
    {
        var harness = new BenchmarkLspHarness();
        try
        {
            if (outOfProcess)
                await harness.StartOutOfProcessAsync(corpusRoot, serverExePath ?? ServerExeLocator.Find()).ConfigureAwait(false);
            else
                await harness.StartAsync(corpusRoot).ConfigureAwait(false);

            var openFeatures = await InteractiveScenarios.OpenFeaturesAsync(harness, corpusRoot, OpenFeatureCount)
                .ConfigureAwait(false);
            harness.SendCorpusProjectLoaded(corpusRoot, corpusAssemblyPath);
            var (line, character) = openFeatures[0].StepPosition;
            if (!await BatchScenarios.PollDefinitionAsync(harness, openFeatures[0].Uri, line, character, 10_000)
                    .ConfigureAwait(false))
                throw new InvalidOperationException("binding discovery did not resolve a corpus step within 10s");

            var featurePaths = Directory
                .EnumerateFiles(Path.Combine(corpusRoot, "Features"), "*.feature", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            var bindingPaths = Directory
                .EnumerateFiles(Path.Combine(corpusRoot, "Bindings"), "*.cs", SearchOption.AllDirectories)
                .Where(p => !Path.GetFileName(p).StartsWith("Benchmark", StringComparison.Ordinal))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            var scenarios = new MembershipScenarios(harness, corpusRoot, featurePaths, bindingPaths, openFeatures);
            scenarios.SendBaseline();
            await Task.Delay(BatchScenarios.RefreshSettleDelay).ConfigureAwait(false);
            return scenarios;
        }
        catch
        {
            await harness.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void SendBaseline() =>
        _harness.SendCorpusProjectFiles(_corpusRoot, baseline: true,
            _featurePaths.Select(p => (p, false, true)).Concat(_bindingPaths.Select(p => (p, true, true))));

    /// <summary>
    /// Re-sends the full baseline and times it to the code lens refresh that ends the full reconcile.
    /// Each repetition re-derives the same state, so repetitions are independent.
    /// </summary>
    public async Task<LatencySummary> BaselineAsync(int repetitions = 5, int timeoutMs = 10_000)
    {
        var recorder = new LatencyRecorder(PerfTargets.MembershipBaseline.Operation);
        for (var rep = 0; rep < repetitions; rep++)
        {
            await Task.Delay(BatchScenarios.RefreshSettleDelay).ConfigureAwait(false);
            var start = Stopwatch.GetTimestamp();
            SendBaseline();
            var ms = await _harness.WaitForCodeLensRefreshAsync(start, timeoutMs).ConfigureAwait(false);
            if (ms is not null) recorder.Add(ms.Value);
        }
        return recorder.Summarize();
    }

    /// <summary>
    /// Alternately removes and re-adds one closed corpus feature, and times each delta to the code lens
    /// refresh after the debounced closed-file rescan. The number includes the rescan debounce.
    /// </summary>
    public async Task<LatencySummary> FeatureDeltaAsync(int repetitions = 6, int timeoutMs = 10_000)
    {
        var recorder = new LatencyRecorder(PerfTargets.MembershipFeatureDelta.Operation);
        var openPaths = _openFeatures.Select(f => f.Uri.GetFileSystemPath()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toggled = _featurePaths.Last(p => !openPaths.Contains(p));

        for (var rep = 0; rep < repetitions; rep++)
        {
            await Task.Delay(BatchScenarios.RefreshSettleDelay).ConfigureAwait(false);
            var added = rep % 2 == 1;
            var start = Stopwatch.GetTimestamp();
            _harness.SendCorpusProjectFiles(_corpusRoot, baseline: false, new[] { (toggled, false, added) });
            var ms = await _harness.WaitForCodeLensRefreshAsync(start, timeoutMs).ConfigureAwait(false);
            if (ms is not null) recorder.Add(ms.Value);
        }

        if (repetitions % 2 == 1)
            _harness.SendCorpusProjectFiles(_corpusRoot, baseline: false, new[] { (toggled, false, true) });
        return recorder.Summarize();
    }

    /// <summary>
    /// Per repetition: adds a fresh binding file to the project, binds one of the open feature's
    /// deliberately unbound steps from it, then removes the file from the project and times that delta
    /// to the diagnostics push that reports the step undefined again.
    /// </summary>
    public async Task<LatencySummary> BindingRemovedAsync(int repetitions = 3, int timeoutMs = 5000)
    {
        var recorder = new LatencyRecorder(PerfTargets.MembershipBindingRemoved.Operation);
        var host = _openFeatures[0];
        var undefinedSteps = BatchScenarios.FindUndefinedStepPositions(host.Text);

        for (var rep = 0; rep < Math.Min(repetitions, undefinedSteps.Count); rep++)
        {
            var (line, character, stepText) = undefinedSteps[rep];
            var csPath = Path.Combine(_corpusRoot, "Bindings", $"BenchmarkMembershipRemoved{rep}.cs");
            var csUri = DocumentUri.FromFileSystemPath(csPath);

            _harness.SendCorpusProjectFiles(_corpusRoot, baseline: false, new[] { (csPath, true, true) });
            _harness.OpenCSharp(csUri, 1, BatchScenarios.BindingSource("MembershipPlaceholder" + rep, "no match at all " + rep));
            await Task.Delay(200).ConfigureAwait(false);
            _harness.ChangeCSharp(csUri, 2, BatchScenarios.BindingSource("MembershipBound" + rep, Regex.Escape(stepText)));
            if (!await BatchScenarios.PollDefinitionAsync(_harness, host.Uri, line, character, timeoutMs).ConfigureAwait(false))
                continue;

            // Let the bind's own diagnostics push and refresh debounces finish first, so the push timed
            // below is the one the removal causes.
            await Task.Delay(BatchScenarios.RefreshSettleDelay).ConfigureAwait(false);
            var start = Stopwatch.GetTimestamp();
            _harness.SendCorpusProjectFiles(_corpusRoot, baseline: false, new[] { (csPath, true, false) });
            var ms = await _harness.WaitForDiagnosticsAsync(host.Uri, start, timeoutMs).ConfigureAwait(false);
            if (ms is not null) recorder.Add(ms.Value);
        }

        return recorder.Summarize();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _harness.DisposeAsync();
}
