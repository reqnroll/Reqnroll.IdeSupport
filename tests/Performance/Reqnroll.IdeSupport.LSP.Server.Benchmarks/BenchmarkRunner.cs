#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Corpus;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Harness;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Latency;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Reporting;
using Reqnroll.IdeSupport.LSP.Server.Benchmarks.Scenarios;

namespace Reqnroll.IdeSupport.LSP.Server.Benchmarks;

/// <summary>
/// Drives the Performance Verification Layer 2 interactive benchmark suite against the committed
/// corpus and reports per-operation latency percentiles. Absolute performance thresholds are
/// asserted only on a designated
/// reference machine (or with <c>--assert</c>); elsewhere the run is report-only and exits 0.
/// </summary>
public static class BenchmarkRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        var warmup = IntArg(args, "--warmup", 10);
        var measured = IntArg(args, "--iterations", 50);
        // Default to the full committed corpus (50 files, ~1,350 steps): a smaller default
        // undershoots the scale needed to reliably reproduce dispatch-pipeline contention, so
        // routine runs would never get close to it.
        var fileCount = IntArg(args, "--files", 50);
        var outPath = StringArg(args, "--out");
        var corpusAssembly = StringArg(args, "--corpus-assembly") ?? CorpusAssemblyLocator.TryFind();
        var includeBatch = !args.Contains("--no-batch");
        var outOfProcess = args.Contains("--out-of-process");
        var serverExe = StringArg(args, "--server-exe") ?? (outOfProcess ? ServerExeLocator.Find() : null);
        var gate = ReferenceMachine.FromEnvironment(args);

        // Hermeticity prerequisite for the benchmarks: the outcome store must never read or
        // write the developer's real %LOCALAPPDATA%\Reqnroll\test-outcomes.json. Set before the first
        // server starts — the path is resolved once, when the store's persistence is constructed.
        using var outcomes = TestOutcomePersistenceRedirect.Begin();

        var corpusRoot = CorpusLocator.FindCorpusRoot();
        var manifest = CorpusManifest.Load(CorpusLocator.ManifestPath(corpusRoot));

        Console.WriteLine($"Running interactive benchmarks against corpus at {corpusRoot}");
        Console.WriteLine($"  warmup={warmup} iterations={measured} files={fileCount} " +
                          $"assert={gate.AssertThresholds} out-of-process={outOfProcess}");
        Console.WriteLine(corpusAssembly is not null
            ? $"  corpus bindings assembly: {corpusAssembly}"
            : "  corpus bindings assembly: not found (build Reqnroll.IdeSupport.LSP.Server.Benchmarks.Corpus " +
              "first to enable the binding-discovery batch scenarios and primed bound-state numbers)");

        await using var harness = new BenchmarkLspHarness();
        string transport;
        if (outOfProcess)
        {
            Console.WriteLine($"  spawning server exe over stdio: {serverExe}");
            await harness.StartOutOfProcessAsync(corpusRoot, serverExe!).ConfigureAwait(false);
            transport = "out-of-process (spawned exe over stdio)";
        }
        else
        {
            await harness.StartAsync(corpusRoot).ConfigureAwait(false);
            transport = "in-process (in-memory pipe)";
        }

        var features = await InteractiveScenarios.OpenFeaturesAsync(harness, corpusRoot, fileCount).ConfigureAwait(false);
        var scenarios = new InteractiveScenarios(harness, features, warmup, measured);

        if (corpusAssembly is not null)
        {
            // Prime the registry against the built corpus bindings assembly before driving the
            // bound-state benchmarks (definition cache-hit, step completion), so their numbers
            // reflect a populated match cache rather than an empty (unbound) registry.
            harness.SendCorpusProjectLoaded(corpusRoot, corpusAssembly);
            await WaitForBindingDiscoveryAsync(harness, features[0]).ConfigureAwait(false);
        }

        var summaries = new List<(PerfTarget Target, LatencySummary Summary)>();

        // A scenario that throws or records no samples is reported as skipped with the reason, so
        // one broken scenario cannot hide the rest of the table.
        var skippedAtRuntime = new List<SkippedBatchScenario>();
        async Task RunOrSkipAsync(PerfTarget target, Func<Task<LatencySummary>> run)
        {
            try
            {
                summaries.Add((target, await run().ConfigureAwait(false)));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  SKIPPED {target.Operation}: {ex.GetType().Name}: {ex.Message}");
                skippedAtRuntime.Add(new SkippedBatchScenario(target, $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        await RunOrSkipAsync(PerfTargets.SemanticTokensFull, () => scenarios.SemanticTokensAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.SemanticTokensDelta, () => scenarios.SemanticTokensDeltaAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.DocumentSymbol, () => scenarios.DocumentSymbolAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FoldingRange, () => scenarios.FoldingRangeAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.CompletionKeyword, () => scenarios.KeywordCompletionAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.CompletionStep, () => scenarios.StepCompletionAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.DefinitionCacheHit, () => scenarios.DefinitionAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FindStepDefinitions, () => scenarios.FindStepDefinitionsAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.StepPrepareRename, () => scenarios.PrepareRenameAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.RenameTargets, () => scenarios.RenameTargetsAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FindStepUsages, () => scenarios.FindStepUsagesAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.StepReferences, () => scenarios.StepReferencesAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FindHooks, () => scenarios.FindHooksAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.StepCodeLens, () => scenarios.StepCodeLensAsync(corpusRoot)).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FeatureHookCodeLens, () => scenarios.FeatureHookCodeLensAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.HookMatchCountCodeLens, () => scenarios.HookMatchCountCodeLensAsync(corpusRoot)).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.FindMatchingScenarios, () => scenarios.FindMatchingScenariosAsync(corpusRoot)).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.ResolveTestTargets, () => scenarios.ResolveTestTargetsAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.InlayHint, () => scenarios.InlayHintAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.CodeAction, () => scenarios.CodeActionAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.DocumentFormatting, () => scenarios.DocumentFormattingAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.RangeFormatting, () => scenarios.RangeFormattingAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.OnTypeFormatting, () => scenarios.OnTypeFormattingAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.PublishDiagnostics, () => scenarios.DiagnosticsPushAsync()).ConfigureAwait(false);
        await RunOrSkipAsync(PerfTargets.CSharpDiagnosticsPush, () => scenarios.CSharpDiagnosticsPushAsync(corpusRoot)).ConfigureAwait(false);

        // ── The LSP-server test-outcome pipeline ────────────────────
        // registerRun runs first on purpose: its very first call on a server is what binds the
        // loopback listener, and the scenario reports that one-off bind cost separately, so it must
        // not be a call the seeding below has already made.
        await RunOrSkipAsync(PerfTargets.RegisterTestRun, () => scenarios.RegisterTestRunAsync()).ConfigureAwait(false);

        // Seed the store through the listener (no vstest needed) so the lookups have something real to
        // find. Gated on the corpus assembly because its path is the seeded result's container, and a
        // container that exists on disk is what makes the outcome fresh rather than a stale artefact.
        SeededTestOutcome? seededOutcome = null;
        if (corpusAssembly is not null)
        {
            Console.WriteLine("Seeding the outcome store (registerRun -> loopback NDJSON)...");
            seededOutcome = await TestOutcomeScenarios.SeedAsync(harness, corpusAssembly).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.GetTestOutcome, () => scenarios.GetTestOutcomeAsync(seededOutcome)).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.GetTestOutcomeFound, () => scenarios.GetTestOutcomeFoundAsync(seededOutcome)).ConfigureAwait(false);
        }
        await RunOrSkipAsync(PerfTargets.GetTestOutcomeNotFound, () => scenarios.GetTestOutcomeNotFoundAsync()).ConfigureAwait(false);

        // Batch scenarios (coarse wall-clock). Cold start spins up fresh servers, so it is opt-out
        // via --no-batch for quick interactive-only runs.
        List<(double initMs, double parseMs)>? coldStartPhases = null;
        if (includeBatch)
        {
            Console.WriteLine($"Running batch scenarios (cold-start scan, out-of-process={outOfProcess})...");
            coldStartPhases = new List<(double initMs, double parseMs)>();
            await RunOrSkipAsync(PerfTargets.ColdStartScan, () => BatchScenarios.ColdStartScanAsync(
                    corpusRoot, outOfProcess: outOfProcess, serverExePath: serverExe,
                    phases: coldStartPhases)).ConfigureAwait(false);

            Console.WriteLine("Running reconciliation/push batch scenarios (watched-files reconfig, refresh pushes)...");
            await RunOrSkipAsync(PerfTargets.WatchedFilesReconfig,
                () => BatchScenarios.WatchedFilesReconfigAsync(harness, corpusRoot, features[0])).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.SemanticTokensRefresh, () => BatchScenarios.SemanticTokensRefreshAsync(harness, features)).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.InlayHintRefresh, () => BatchScenarios.InlayHintRefreshAsync(harness, features)).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.CodeLensRefresh, () => BatchScenarios.CodeLensRefreshAsync(harness, corpusRoot, features[0].Text)).ConfigureAwait(false);
        }

        // Binding-discovery batch scenarios: only measurable once a built corpus bindings assembly
        // is available (see Reqnroll.IdeSupport.LSP.Server.Benchmarks.Corpus). Otherwise reported as
        // skipped rather than measured against an empty registry.
        var skipped = BatchScenarios.UnavailableDiscoveryScenarios(corpusAssembly).ToList();
        if (seededOutcome is null)
            skipped.AddRange(TestOutcomeScenarios.UnavailableScenarios(corpusAssembly));

        // Test-outcome pipeline batch scenarios (ingest burst, persistence scale, changed push).
        if (includeBatch)
        {
            Console.WriteLine("Running test-outcome pipeline scenarios (ingest burst, changed push, persistence scale)...");

            // One result per corpus test case for the realistic scale, then the issue's 2,000-scenario
            // stress size — both reported under the one label, with the per-scale breakdown printed.
            var outcomeProbeSource = corpusAssembly ?? TestOutcomeScenarios.UnseededAssemblyPath;
            var ingestScales = new (int ResultCount, int Repetitions)[]
            {
                (manifest.Fingerprint.ScenarioCount + manifest.Fingerprint.ScenarioOutlineCount, 3),
                (2_000, 1),
            };
            await RunOrSkipAsync(PerfTargets.TestOutcomesIngestBurst, () => TestOutcomeScenarios.IngestBurstAsync(
                    harness, outcomes.FilePath, outcomeProbeSource, ingestScales)).ConfigureAwait(false);

            await RunOrSkipAsync(PerfTargets.TestOutcomesChanged, () => TestOutcomeScenarios.ChangedPushAsync(harness, outcomeProbeSource)).ConfigureAwait(false);

            // The persistence-scale scenarios own a deliberately large fixture file, so they run under
            // their own redirected store path (see TestOutcomePersistenceRedirect.UseStore): sharing the
            // run's own file would let a listener Save — which can fire at any moment, whenever a
            // connection closes — overwrite the fixture between writing it and reading it back.
            var scaleStorePath = outcomes.ForFile("persistence-scale.json");
            var scaleContainerDirectory = Path.Combine(outcomes.ContainerDirectory, "scale");
            using (outcomes.UseStore(scaleStorePath))
            {
                await RunOrSkipAsync(PerfTargets.TestOutcomesPersistenceLoad, () => TestOutcomeScenarios.PersistenceLoadAsync(
                        corpusRoot, scaleStorePath, scaleContainerDirectory)).ConfigureAwait(false);

                // Save runs after the load: it rewrites the very file the load scenario reads, so running
                // them in this order keeps each measurement's fixture intact.
                await RunOrSkipAsync(PerfTargets.TestOutcomesPersistenceSave, () => TestOutcomeScenarios.PersistenceSaveAsync(
                        corpusRoot, scaleStorePath, scaleContainerDirectory)).ConfigureAwait(false);
            }
        }

        // Unlike the corpusAssembly-gated group above, this needs no compiled assembly — it opens
        // its own throwaway, syntax-discovered .cs/.feature pair per repetition
        // (measures the registry-commit cost that StepRename above does not include).
        if (includeBatch)
        {
            Console.WriteLine("Running rename apply-commit scenario (registry reparse on confirmed apply, issue #671)...");
            await RunOrSkipAsync(PerfTargets.RenameApplyCommit,
                () => BatchScenarios.RenameApplyCommitAsync(harness, corpusRoot, features[0])).ConfigureAwait(false);
        }
        if (includeBatch && corpusAssembly is not null)
        {
            Console.WriteLine("Running binding-discovery batch scenarios (Roslyn re-discovery, reflection discovery)...");
            await RunOrSkipAsync(PerfTargets.RoslynReDiscovery, () => BatchScenarios.RoslynReDiscoveryAsync(harness, corpusRoot, features[0].Uri, features[0].Text)
                    ).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.ReflectionDiscovery, () => BatchScenarios.ReflectionDiscoveryAsync(corpusRoot, corpusAssembly)
                    ).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.CSharpRapidEditBurst, () => BatchScenarios.CSharpRapidEditBurstAsync(harness, corpusRoot, features[0].Uri, features[0].Text)
                    ).ConfigureAwait(false);

            Console.WriteLine("Running workspace-wide batch scenarios (step rename, find unused step definitions)...");
            await RunOrSkipAsync(PerfTargets.StepRename,
                () => BatchScenarios.StepRenameAsync(harness, features)).ConfigureAwait(false);
            await RunOrSkipAsync(PerfTargets.FindUnusedStepDefinitions, () => BatchScenarios.FindUnusedStepDefinitionsAsync(harness)).ConfigureAwait(false);

            // On a server of their own: a baseline makes the membership index the only judge of which
            // files belong to the project, which would change what the scenarios above measure.
            Console.WriteLine("Running project-membership scenarios (projectFiles baseline, feature delta, binding removal)...");
            MembershipScenarios? membership = null;
            try
            {
                membership = await MembershipScenarios.CreateAsync(corpusRoot, corpusAssembly, outOfProcess, serverExe)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  SKIPPED project-membership scenarios: {ex.GetType().Name}: {ex.Message}");
                foreach (var target in new[] { PerfTargets.MembershipBaseline, PerfTargets.MembershipFeatureDelta, PerfTargets.MembershipBindingRemoved })
                    skippedAtRuntime.Add(new SkippedBatchScenario(target, $"{ex.GetType().Name}: {ex.Message}"));
            }
            if (membership is not null)
            {
                await using (membership)
                {
                    await RunOrSkipAsync(PerfTargets.MembershipBaseline, () => membership.BaselineAsync()).ConfigureAwait(false);
                    await RunOrSkipAsync(PerfTargets.MembershipFeatureDelta, () => membership.FeatureDeltaAsync()).ConfigureAwait(false);
                    await RunOrSkipAsync(PerfTargets.MembershipBindingRemoved, () => membership.BindingRemovedAsync()).ConfigureAwait(false);
                }
            }
        }

        // Dispatch-fairness / head-of-line-blocking checks. Each fires a storm of concurrent activity and races it against
        // a cheap read on a file/range the storm never touches. Needs at least two open files (storm
        // set + probe); skipped below that.
        var contentionChecks = new List<ContentionCheck>();
        if (features.Count >= 2)
        {
            Console.WriteLine("Running dispatch-fairness scenario (many tabs restored / solution reload storm)...");
            var restoredFiles = features.Take(features.Count - 1).ToList();
            var probe = features[^1];
            contentionChecks.Add(await new WorkspaceReloadContentionScenario(
                harness, restoredFiles, probe, new WorkspaceReloadContentionOptions())
                .RunAsync().ConfigureAwait(false));

            Console.WriteLine("Running dispatch-fairness scenario (concurrent Run CodeLens resolveTestTargets callers " +
                               "against one very large feature file, issue #495)...");
            var resolveTestTargetsContention = await ResolveTestTargetsContentionScenario.CreateAsync(
                harness, corpusRoot, probe, new ResolveTestTargetsContentionOptions()).ConfigureAwait(false);
            contentionChecks.Add(await resolveTestTargetsContention.RunAsync().ConfigureAwait(false));

            if (corpusAssembly is not null)
            {
                Console.WriteLine("Running dispatch-fairness scenario (repeated rebuild-refresh projectLoaded " +
                                   "storm, issue #542)...");
                contentionChecks.Add(await new RebuildRefreshContentionScenario(
                    harness, corpusRoot, corpusAssembly, probe, new RebuildRefreshContentionOptions())
                    .RunAsync().ConfigureAwait(false));
            }

            Console.WriteLine("Running dispatch-fairness scenario (rename under a concurrent didChange " +
                               "storm, issue #671 R8)...");
            try
            {
                contentionChecks.Add(await new RenameSerialLaneContentionScenario(
                    harness, restoredFiles, probe, new RenameSerialLaneContentionOptions())
                    .RunAsync().ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  SKIPPED {RenameSerialLaneContentionScenario.Operation}: " +
                                  $"{ex.GetType().Name}: {ex.Message}");
            }

            if (seededOutcome is not null)
            {
                Console.WriteLine("Running dispatch-fairness scenario (test-outcome fan-out: a streaming run's " +
                                   "changed pushes racing concurrent Run CodeLens recomputes, issue #714)...");
                var outcomeFanOut = await TestOutcomesContentionScenario.CreateAsync(
                    harness, corpusRoot, probe, seededOutcome, new TestOutcomesContentionOptions())
                    .ConfigureAwait(false);
                contentionChecks.Add(await outcomeFanOut.RunAsync().ConfigureAwait(false));
            }
        }

        var results = summaries.Select(s => new OperationResult(s.Target, s.Summary)).ToList();
        var report = new BenchmarkReport(
            MachineName: Environment.MachineName,
            AssertThresholds: gate.AssertThresholds,
            TimestampUtc: DateTimeOffset.UtcNow,
            CorpusDescription: $"{manifest.Fingerprint.FeatureFileCount} features, " +
                               $"{manifest.Fingerprint.StepDefinitionPatternCount} patterns, " +
                               $"{manifest.Fingerprint.StepCount} steps",
            Results: results,
            Skipped: skipped.Concat(skippedAtRuntime).ToList(),
            Transport: transport,
            ContentionChecks: contentionChecks.Count > 0 ? contentionChecks : null);

        Console.WriteLine();
        Console.WriteLine(report.ToConsoleTable());

        // Phase breakdown for cold-start: shows how the total is split between the LSP initialize
        // handshake (process spawn + CLR bootstrap + our DI init) and the workspace parse phase.
        if (coldStartPhases is { Count: > 0 })
        {
            var avgInit  = coldStartPhases.Average(p => p.initMs);
            var avgParse = coldStartPhases.Average(p => p.parseMs);
            var avgTotal = avgInit + avgParse;
            Console.WriteLine("Cold-start phase breakdown (averages across repetitions):");
            Console.WriteLine($"  Process spawn + CLR boot + initialize handshake : {avgInit,7:F1} ms  ({avgInit / avgTotal * 100,4:F1}%)");
            Console.WriteLine($"  Workspace parse (first tokens serviceable)       : {avgParse,7:F1} ms  ({avgParse / avgTotal * 100,4:F1}%)");
            Console.WriteLine($"  Total                                            : {avgTotal,7:F1} ms");
        }

        if (!string.IsNullOrEmpty(outPath))
        {
            File.WriteAllText(outPath, report.ToJson());
            Console.WriteLine($"Wrote results JSON to {outPath}");
        }

        // Performance gating: fail the process only on a designated reference machine.
        if (gate.AssertThresholds && !report.AllPassed)
        {
            Console.Error.WriteLine("FAIL: one or more performance targets missed on the reference machine.");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Polls <c>textDocument/definition</c> on a step known to be bound in the corpus (see
    /// <c>CorpusGenerator</c> — "Given precondition N is met" always binds) until it resolves to a
    /// real location, i.e. the async binding-discovery + match pass triggered by
    /// <c>reqnroll/projectLoaded</c> has completed. Falls through after the timeout so a slow/failed
    /// discovery degrades to the previous (unprimed) behaviour rather than hanging the run.
    /// </summary>
    private static async Task WaitForBindingDiscoveryAsync(BenchmarkLspHarness harness, OpenFeature feature, int timeoutMs = 10_000)
    {
        var (line, character) = feature.StepPosition;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var location = await harness.RequestAsync<LocationOrLocationLinks?>(
                "textDocument/definition",
                new DefinitionParams
                {
                    TextDocument = new TextDocumentIdentifier { Uri = feature.Uri },
                    Position = new Position(line, character),
                }).ConfigureAwait(false);
            if (location is not null && location.Any()) return;
            await Task.Delay(50).ConfigureAwait(false);
        }
        Console.WriteLine("  warning: binding discovery did not resolve a definition within the timeout; " +
                           "bound-state benchmarks may run against an unprimed registry.");
    }

    private static int IntArg(string[] args, string name, int fallback)
    {
        var idx = Array.IndexOf(args, name);
        return idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var v) ? v : fallback;
    }

    private static string? StringArg(string[] args, string name)
    {
        var idx = Array.IndexOf(args, name);
        return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
    }
}
