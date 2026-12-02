using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Gherkin.Ast;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.CSharp;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;

namespace Reqnroll.IdeSupport.LSP.Core.Bindings;

/// <summary>
/// The immutable set of step definitions and hooks discovered for a project, plus the matching
/// logic (regex/scope/overload resolution) that resolves a Gherkin step or scenario against
/// them. Each mutation (connector refresh, Roslyn per-file patch) produces a new instance with
/// a bumped <see cref="Version"/>.
/// </summary>
[DebuggerDisplay("{Version}_{ProjectHash}")]
public record ProjectBindingRegistry
{
    private const string DataTableDefaultTypeName = TypeShortcuts.ReqnrollTableType;
    private const string DocStringDefaultTypeName = TypeShortcuts.StringType;
    /// <summary>Sentinel registry used before any bindings have been discovered for a project.</summary>
    public static readonly ProjectBindingRegistry Invalid = new(ImmutableArray<ProjectStepDefinitionBinding>.Empty, ImmutableArray<ProjectHookBinding>.Empty);

    private static ProjectBindingImplementationEqualityComparer _equalityComparerForProjectBindingImplementations = new();
    private static int _versionCounter;

    // Keyed by instance rather than an instance field: ProjectBindingRegistry is a record, whose
    // synthesized equality compares every instance field, so a cache field here would silently
    // break structural equality (harmless today -- nothing compares registries structurally --
    // but a footgun worth avoiding). A registry is immutable and replaced wholesale on every
    // mutation, so the index only ever needs building once per instance.
    private static readonly ConditionalWeakTable<ProjectBindingRegistry, StepLiteralIndex> _literalIndexCache = new();

    // Stateless (all fields are static readonly), so one shared instance avoids a fresh
    // allocation on every ReplaceStepDefinitions/ReplaceBindings call.
    private static readonly IStepDefinitionFileParser StepDefinitionParser = new StepDefinitionFileParser();

    private StepLiteralIndex LiteralIndex =>
        _literalIndexCache.GetValue(this, r => StepLiteralIndex.Build(r.StepDefinitions));

    private ProjectBindingRegistry(IEnumerable<ProjectStepDefinitionBinding> stepDefinitions, IEnumerable<ProjectHookBinding> hooks)
    {
        StepDefinitions = stepDefinitions.ToImmutableArray();
        Hooks = hooks.ToImmutableArray();
    }

    /// <summary>Creates a registry from a full set of step definitions and hooks, tagged with the project's content hash.</summary>
    public ProjectBindingRegistry(IEnumerable<ProjectStepDefinitionBinding> stepDefinitions, IEnumerable<ProjectHookBinding> hooks, int projectHash)
        : this(stepDefinitions, hooks)
    {
        ProjectHash = projectHash;
    }

    /// <summary>A process-wide, monotonically increasing version, bumped on every new registry instance.</summary>
    public int Version { get; } = Interlocked.Increment(ref _versionCounter);
    /// <summary>The hash of the project's binding sources at the time of a full (connector/reflection) discovery, or null for a Roslyn patch.</summary>
    public int? ProjectHash { get; }
    /// <summary>True when this registry was produced by an incremental Roslyn per-file patch rather than a full discovery.</summary>
    public bool IsPatched => !ProjectHash.HasValue && !ReferenceEquals(this, Invalid);

    /// <summary>The step definitions in this registry.</summary>
    public ImmutableArray<ProjectStepDefinitionBinding> StepDefinitions { get; }
    /// <summary>The hooks in this registry.</summary>
    public ImmutableArray<ProjectHookBinding> Hooks { get; }

    /// <summary>Returns a short "ProjectBindingRegistry_V{Version}_H{ProjectHash}" identifier for diagnostics/logging.</summary>
    public override string ToString() => $"ProjectBindingRegistry_V{Version}_H{ProjectHash}";

    /// <summary>Returns the hooks (ordered by <see cref="HookType"/> then hook order) that apply to the given scenario.</summary>
    public HookMatchResult MatchScenarioToHooks(Scenario scenario, IGherkinDocumentContext context)
    {
        var hookMatches = Hooks
            .Where(h => h.IsValid && h.Match(scenario, context))
            .OrderBy(h => h.HookType)
            .ThenBy(h => h.HookOrder)
            .ToArray();

        return new HookMatchResult(hookMatches);
    }

    /// <summary>
    /// Matches a Gherkin step against this registry's step definitions, handling scenario
    /// outline placeholder substitution and background multi-scope matching as needed.
    /// </summary>
    public MatchResult MatchStep(Step step, IGherkinDocumentContext context)
    {
        var stepText = step.Text;
        if (context.IsScenarioOutline() && stepText.Contains("<"))
        {
            var stepsWithScopes = GherkinDocumentContextCalculator.GetScenarioOutlineStepsWithContexts(step, context);
            return MatchMultiScope(step, stepsWithScopes);
        }

        if (context.IsBackground())
        {
            var stepsWithScopes = GherkinDocumentContextCalculator.GetBackgroundStepsWithContexts(step, context);
            return MatchMultiScope(step, stepsWithScopes);
        }

        return MatchStep(step, context, stepText);
    }

    private MatchResult MatchStep(Step step, IGherkinDocumentContext context, string stepText) =>
        MatchResult.CreateMultiMatch(MatchSingleContextResult(step, context, stepText));

    private MatchResult MatchMultiScope(Step step,
        IEnumerable<KeyValuePair<string, IGherkinDocumentContext>> stepsWithScopes)
    {
        var matches = stepsWithScopes.Select(swc => MatchSingleContextResult(step, swc.Value, swc.Key))
            .SelectMany(m => m).ToArray();
        var multiMatches = MergeMultiMatches(matches);
        Debug.Assert(multiMatches.Length > 0); // MatchSingleContextResult returns undefined steps as well
        return MatchResult.CreateMultiMatch(multiMatches);
    }

    private MatchResultItem[] MergeMultiMatches(MatchResultItem[] matches)
    {
        var multiMatches = matches.GroupBy(m => m.Type).SelectMany(g =>
        {
            switch (g.Key)
            {
                case MatchResultType.Undefined:
                    return new[] {g.First()};
                case MatchResultType.Ambiguous:
                case MatchResultType.Defined:
                    return MergeSingularMatchResults(g);
                default:
                    throw new InvalidOperationException();
            }
        }).ToArray();
        return multiMatches;
    }

    private IEnumerable<MatchResultItem> MergeSingularMatchResults(IEnumerable<MatchResultItem> results)
    {
        // Value equality, matching HandleScopeOverloads: separately discovered bindings for one
        // method carry distinct but equal implementation instances and must merge into one item.
        foreach (var implGroup in results.GroupBy(r => r.MatchedStepDefinition.Implementation,
                     _equalityComparerForProjectBindingImplementations))
            // yielding the first with error or just the first if there were no errors
            yield return implGroup.FirstOrDefault(mri => mri.HasErrors) ?? implGroup.First();
    }

    private MatchResultItem[] MatchSingleContextResult(Step step, IGherkinDocumentContext context, string stepText)
    {
        // Literal prefilter: narrows the O(bindings) regex-attempt loop below to
        // bindings whose statically-known literal text is actually present in this step, via one
        // Aho-Corasick scan instead of a per-binding regex attempt. See StepLiteralIndex's remarks
        // for why this can never exclude a binding that would have genuinely matched.
        var candidates = LiteralIndex.GetCandidates(stepText).ToArray();
        var sdMatches = candidates
            .Select(sd => sd.Match(step, context, stepText)).Where(m => m != null).ToArray();
        if (!sdMatches.Any())
            return new[] {MatchResultItem.CreateUndefined(step, stepText, FindNearMissErrors(candidates, step, context, stepText))};

        sdMatches = HandleDataTableOverloads(step, sdMatches);
        sdMatches = HandleDocStringOverloads(step, sdMatches);
        sdMatches = HandleArgumentlessOverloads(step, sdMatches);
        sdMatches = HandleScopeOverloads(sdMatches);

        if (sdMatches.Length == 1)
            return new[] {sdMatches[0]};

        return sdMatches.Select(mi => mi.CloneToAmbiguousItem()).ToArray();
    }

    /// <summary>
    /// Near-miss lookup: when a step has no valid match, checks whether any
    /// <em>invalid</em> candidate binding's regex/scope would otherwise have matched it (via
    /// <see cref="ProjectStepDefinitionBinding.WouldMatchIgnoringValidity"/>, which — unlike
    /// <see cref="ProjectStepDefinitionBinding.Match"/> — doesn't short-circuit on
    /// <c>!IsValid</c>) and, if so, returns that binding's <see cref="ProjectBinding.Error"/> so
    /// the step's "undefined" diagnostic can name the real reason instead of a generic "not
    /// found" — e.g. a step-definition method that lost its required <c>static</c> modifier is
    /// still reported as the specific validation failure, not silently as if no binding had ever
    /// existed for it. Returns <see langword="null"/> when no invalid candidate matches
    /// structurally, preserving the existing generic message.
    /// </summary>
    /// <remarks>
    /// <paramref name="candidates"/> is <see cref="LiteralIndex"/>'s own prefiltered set — already
    /// narrowed to bindings whose literal text could possibly appear in <paramref name="stepText"/>
    /// (soundly, per <see cref="StepLiteralIndex"/>'s remarks), so this re-checks only the regex
    /// and scope, not the literal prefilter.
    /// </remarks>
    private static string[]? FindNearMissErrors(
        IEnumerable<ProjectStepDefinitionBinding> candidates, Step step, IGherkinDocumentContext context, string stepText)
    {
        var errors = candidates
            .Where(b => b.Error != null && b.WouldMatchIgnoringValidity(step, context, stepText))
            .Select(b => b.Error)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return errors.Length == 0 ? null : errors;
    }

    /// <summary>
    ///     Selects DataTable overload, this can be eliminated later when we process conversions
    /// </summary>
    private MatchResultItem[] HandleDataTableOverloads(Step step, MatchResultItem[] sdMatches)
    {
        if (step.Argument is DataTable && sdMatches.Length > 1)
        {
            // assuming that sdMatches contains real matches, not match candidates (hints)
            Debug.Assert(sdMatches.All(m => m.Type == MatchResultType.Defined));
            var matchesWithDataTableParameter = sdMatches.Where(m =>
                m.ParameterMatch.DataTableParameterType == DataTableDefaultTypeName).ToArray();
            if (matchesWithDataTableParameter.Any())
                sdMatches = matchesWithDataTableParameter;
        }

        return sdMatches;
    }

    /// <summary>
    ///     Selects DocString overload, this can be eliminated later when we process conversions
    /// </summary>
    private MatchResultItem[] HandleDocStringOverloads(Step step, MatchResultItem[] sdMatches)
    {
        if (step.Argument is DocString && sdMatches.Length > 1)
        {
            // assuming that sdMatches contains real matches, not match candidates (hints)
            Debug.Assert(sdMatches.All(m => m.Type == MatchResultType.Defined));
            var matchesWithDocStringParameter = sdMatches.Where(m =>
                m.ParameterMatch.DocStringParameterType == DocStringDefaultTypeName).ToArray();
            if (matchesWithDocStringParameter.Any())
                sdMatches = matchesWithDocStringParameter;
        }

        return sdMatches;
    }

    /// <summary>
    ///     Selects argumentless overload, this can be eliminated later when we process conversions(?)
    /// </summary>
    private MatchResultItem[] HandleArgumentlessOverloads(Step step, MatchResultItem[] sdMatches)
    {
        if (step.Argument == null && sdMatches.Length > 1)
        {
            // assuming that sdMatches contains real matches, not match candidates (hints)
            Debug.Assert(sdMatches.All(m => m.Type == MatchResultType.Defined));

            var matchesWithoutParameterError = sdMatches.Where(m => !m.ParameterMatch.HasError).ToArray();
            if (matchesWithoutParameterError.Length == 1)
            {
                var candidatingMatch = matchesWithoutParameterError[0];
                if (sdMatches.All(m => m == candidatingMatch ||
                                       m.ParameterMatch.ParameterTypes.Length ==
                                       m.ParameterMatch.StepTextParameters.Length + 1))
                    return matchesWithoutParameterError;
            }
        }

        return sdMatches;
    }

    /// <summary>
    ///     Selects scoped overload
    /// </summary>
    private MatchResultItem[] HandleScopeOverloads(MatchResultItem[] sdMatches)
    {
        if (sdMatches.Length > 1)
        {
            // assuming that sdMatches contains real matches, not match candidates (hints)
            Debug.Assert(sdMatches.All(m => m.Type == MatchResultType.Defined));
            var matchesWithScope = sdMatches.Where(m =>
                m.MatchedStepDefinition.Scope != null).ToArray();
            if (matchesWithScope.Any())
            {
                // Group matches by everything except the Scope property
                // and take the first item from each group
                sdMatches = matchesWithScope
                    .GroupBy(m => m.MatchedStepDefinition.Implementation, _equalityComparerForProjectBindingImplementations)
                    .Select(g => g.First())
                    .ToArray();
            }
        }

        return sdMatches;
    }

    /// <summary>Creates a registry from step definitions and hooks with no known project hash (e.g. an incremental patch).</summary>
    public static ProjectBindingRegistry FromBindings(
        IEnumerable<ProjectStepDefinitionBinding> projectStepDefinitionBindings, IEnumerable<ProjectHookBinding>? hooks = null) => new(projectStepDefinitionBindings, hooks ?? Array.Empty<ProjectHookBinding>());

    /// <summary>Returns a new registry with the given step definitions appended to this one's, keeping the same hooks.</summary>
    public ProjectBindingRegistry WithStepDefinitions(
        IEnumerable<ProjectStepDefinitionBinding> projectStepDefinitionBindings)
    {
        var stepDefinitions = StepDefinitions.ToList();
        stepDefinitions.AddRange(projectStepDefinitionBindings);
        return new ProjectBindingRegistry(stepDefinitions, Hooks);
    }

    /// <summary>Returns a new registry with <paramref name="original"/> swapped for <paramref name="replacement"/>.</summary>
    public ProjectBindingRegistry ReplaceStepDefinition(ProjectStepDefinitionBinding original,
        ProjectStepDefinitionBinding replacement)
    {
        return new ProjectBindingRegistry(StepDefinitions.Select(sd => sd == original ? replacement : sd), Hooks);
    }

    /// <summary>Returns a new registry containing only the step definitions matching <paramref name="predicate"/>, keeping the same hooks.</summary>
    public ProjectBindingRegistry Where(Func<ProjectStepDefinitionBinding, bool> predicate) =>
        new(StepDefinitions.Where(predicate), Hooks);

    /// <summary>Re-parses <paramref name="stepDefinitionFile"/> and replaces its step definitions, leaving bindings from other files untouched.</summary>
    public async Task<ProjectBindingRegistry> ReplaceStepDefinitions(CSharpStepDefinitionFile stepDefinitionFile)
    {
        var projectStepDefinitionBindings = await StepDefinitionParser.Parse(stepDefinitionFile);
        return Where(binding => !IsSameSourceFile(binding.Implementation.SourceLocation?.SourceFile, stepDefinitionFile.FullName))
            .WithStepDefinitions(projectStepDefinitionBindings);
    }

    /// <summary>
    /// Replaces all step definitions and hooks originating from the given C# source file with
    /// freshly discovered ones, leaving bindings from other files untouched. This is the
    /// per-file replacement used by Roslyn/C# source-level binding discovery.
    /// </summary>
    /// <remarks>
    /// A binding is also dropped from the "other files" side when it's superseded by identity
    /// (see <see cref="BindingIdentity"/>) by one of the freshly parsed bindings, even if
    /// <see cref="IsSameSourceFile"/> says it comes from a different file. This is a safety net
    /// against duplicate bindings: the reflection connector's and Roslyn's source paths for the
    /// very same file can legitimately disagree (a PDB path baked in from a devcontainer/CI build
    /// vs. the live LSP workspace path; a stale/unreadable PDB source location that resolves to
    /// null; a stale IDE-side cache), so path comparison alone can fail to recognize an existing
    /// binding as belonging to the file being reconciled -- leaving it in place alongside its
    /// freshly discovered replacement and surfacing as a false "ambiguous step" (the same method
    /// reported twice, once by its connector-style short name and once by its Roslyn-style
    /// fully-qualified name).
    /// </remarks>
    public async Task<ProjectBindingRegistry> ReplaceBindings(
        CSharpStepDefinitionFile stepDefinitionFile, Action<string>? diagnostics = null)
    {
        var parsed = await StepDefinitionParser.ParseBindings(stepDefinitionFile);

        bool FromOtherFile(ProjectBinding binding) =>
            !IsSameSourceFile(binding.Implementation.SourceLocation?.SourceFile, stepDefinitionFile.FullName);

        var newStepDefinitionIdentities = new HashSet<(ScenarioBlock StepDefinitionType, string Identity)>(
            parsed.StepDefinitions.Select(sd => (sd.StepDefinitionType, Identity: BindingIdentity(sd.Implementation))));
        var newHookIdentities = new HashSet<(HookType HookType, string Identity)>(
            parsed.Hooks.Select(h => (h.HookType, Identity: BindingIdentity(h.Implementation))));

        bool NotSupersededStepDefinition(ProjectStepDefinitionBinding sd) =>
            FromOtherFile(sd) &&
            !newStepDefinitionIdentities.Contains((sd.StepDefinitionType, BindingIdentity(sd.Implementation)));

        bool NotSupersededHook(ProjectHookBinding h) =>
            FromOtherFile(h) &&
            !newHookIdentities.Contains((h.HookType, BindingIdentity(h.Implementation)));

        // Diagnostic safety net for the duplicate-bindings failure mode: an
        // existing binding whose source file *name* matches the file being reconciled but whose
        // full path doesn't (SameSourceFile=false) is exactly the shape that identity requires
        // is caught. Silent in the overwhelmingly common case (nothing matches by name alone);
        // only logs when that shape is actually present, so it's cheap to leave in permanently
        // rather than needing to be specially deployed to catch a rare recurrence. Superseded
        // should always read true here — it's the signal to watch for a false reading of that.
        if (diagnostics != null)
        {
            var targetFileName = Path.GetFileName(stepDefinitionFile.FullName);
            var suspects = StepDefinitions
                .Where(sd => string.Equals(
                    sd.Implementation.SourceLocation?.SourceFile is { } f ? Path.GetFileName(f) : null,
                    targetFileName, StringComparison.OrdinalIgnoreCase))
                .Where(FromOtherFile)
                .ToList();

            if (suspects.Count > 0)
            {
                diagnostics(
                    $"[DIAG-DUP] '{stepDefinitionFile.FullName}': {suspects.Count} existing binding(s) " +
                    "share this file's name under a different path — verifying identity-based supersede:");
                foreach (var sd in suspects)
                {
                    var identity = BindingIdentity(sd.Implementation);
                    var superseded = newStepDefinitionIdentities.Contains((sd.StepDefinitionType, identity));
                    diagnostics(
                        $"[DIAG-DUP]   {sd.StepDefinitionType} Method='{sd.Implementation.Method}' " +
                        $"Identity='{identity}' OldSourceFile='{sd.Implementation.SourceLocation?.SourceFile}' " +
                        $"Superseded={superseded}");
                }
            }
        }

        // Arguments the parse could not evaluate take the value the replaced binding had: the
        // connector's compiled value after a build, so an edit elsewhere in the file does not lose it.
        var stepDefinitions = UnresolvedArgumentCarryOver.Apply(
            parsed.StepDefinitions.ToList(), StepDefinitions.Where(sd => !NotSupersededStepDefinition(sd)), BindingIdentity);
        var hooks = UnresolvedArgumentCarryOver.Apply(
            parsed.Hooks.ToList(), Hooks.Where(h => !NotSupersededHook(h)), BindingIdentity);

        return new ProjectBindingRegistry(
            StepDefinitions.Where(NotSupersededStepDefinition).Concat(stepDefinitions),
            Hooks.Where(NotSupersededHook).Concat(hooks));
    }

    /// <summary>
    /// A path-independent identity for a binding's implementation: its method identity plus its
    /// parameter types, each normalized (see <see cref="BindingMethodIdentity"/>, shared with
    /// <see cref="BindingId"/> so both recognize the very same method regardless of which
    /// discovery path produced it). Used by <see cref="ReplaceBindings"/> to
    /// recognize that an existing binding and a freshly parsed one describe the same method even
    /// when their source-file paths don't match.
    /// </summary>
    private static string BindingIdentity(ProjectBindingImplementation implementation) =>
        $"{BindingMethodIdentity.NormalizeMethod(implementation.Method)}|" +
        $"{string.Join(",", implementation.ParameterTypes.Select(BindingMethodIdentity.NormalizeParameterType))}";

    /// <summary>
    /// Compares the step-definition expressions for <paramref name="sourceFile"/> between
    /// <paramref name="before"/> and <paramref name="after"/>, keyed by
    /// <c>(StepDefinitionType, Method, ParameterTypes)</c> rather than source line -- an edit
    /// elsewhere in the file shifts line numbers without changing binding identity, and line
    /// number is deliberately excluded from this comparison. Returns <see langword="true"/> if a
    /// binding for this file was added, removed, had its matched expression or scope change, or had its
    /// <see cref="ProjectBinding.Error"/> change; edits to method bodies, comments, or anything
    /// else that doesn't touch either report no change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A method can carry multiple attributes of the same step type with the same parameter
    /// types but different expression text (e.g. two <c>[When(...)]</c> on one method), which
    /// collapse to the same key. Bindings are therefore grouped by key and compared as a sorted
    /// multiset of expression/error pairs per key, rather than a single expression per key.
    /// </para>
    /// <para>
    /// <see cref="ProjectBinding.Error"/> is included because a binding's validity
    /// affects matching independent of its expression text: <c>ProjectStepDefinitionBinding.Match</c>
    /// returns <see langword="null"/> whenever <c>!IsValid</c>, so a binding transitioning
    /// valid⇄invalid (e.g. a step-definition method losing/gaining a required <c>static</c>
    /// modifier, with no expression text touched at all) changes which steps this binding
    /// matches -- and, for .cs binding-validation diagnostics specifically, is the only thing
    /// that changed at all. Without this, that edit would report no change and callers relying
    /// on this method to decide whether to notify (<c>ConnectorBindingRegistryProvider.ApplyRoslynFileUpdateAsync</c>)
    /// would silently skip it.
    /// </para>
    /// <para>
    /// The scope (formatted via <see cref="Documents.BindingScope.ToString"/>) is included for the same
    /// reason: adding or changing a <c>[Scope]</c> changes which scenarios the binding matches without
    /// touching its expression, so the step-usage CodeLens and match cache would otherwise stay stale
    /// until the next full rebuild. <see cref="HasHookChanges"/> has always compared hook scopes.
    /// </para>
    /// <para>
    /// <see cref="ProjectBinding.Unresolved"/> is included because an unresolved scope value leaves the
    /// formatted scope looking unchanged while the binding stops matching. Both signatures include it.
    /// </para>
    /// </remarks>
    public static bool HasExpressionChanges(
        ProjectBindingRegistry before, ProjectBindingRegistry after, string sourceFile)
    {
        static string Key(ProjectStepDefinitionBinding b) =>
            $"{b.StepDefinitionType}|{b.Implementation.Method}|{string.Join(",", b.Implementation.ParameterTypes)}";

        static string Signature(ProjectStepDefinitionBinding b) =>
            $"{b.Expression}|{b.Scope?.ToString() ?? string.Empty}|{b.Error}|{b.Unresolved}";

        bool OwnedByFile(ProjectStepDefinitionBinding b) =>
            IsSameSourceFile(b.Implementation.SourceLocation?.SourceFile, sourceFile);

        static Dictionary<string, List<string>> GroupExpressionsByKey(IEnumerable<ProjectStepDefinitionBinding> bindings) =>
            bindings.GroupBy(Key).ToDictionary(
                g => g.Key,
                g => g.Select(Signature).OrderBy(s => s, StringComparer.Ordinal).ToList());

        var beforeByKey = GroupExpressionsByKey(before.StepDefinitions.Where(OwnedByFile));
        var afterByKey  = GroupExpressionsByKey(after.StepDefinitions.Where(OwnedByFile));

        if (beforeByKey.Count != afterByKey.Count)
            return true;

        foreach (var entry in beforeByKey)
        {
            if (!afterByKey.TryGetValue(entry.Key, out var newExpressions) || !newExpressions.SequenceEqual(entry.Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Compares the hook bindings for <paramref name="sourceFile"/> between
    /// <paramref name="before"/> and <paramref name="after"/>, keyed by
    /// <c>(HookType, Method, ParameterTypes)</c> the same way <see cref="HasExpressionChanges"/>
    /// keys step definitions. Returns <see langword="true"/> if a hook for this file was added,
    /// removed, had its scope or order change, or had its <see cref="ProjectBinding.Error"/>
    /// change; edits to method bodies, comments, or anything else that doesn't touch any of those
    /// report no change.
    /// </summary>
    /// <remarks>
    /// Added alongside <see cref="HasExpressionChanges"/> to close a gap where hook-only edits
    /// (e.g. adding <c>[BeforeScenario]</c>, changing its tag scope) were silently re-discovered
    /// into the live registry by Roslyn but never triggered a
    /// <c>BindingRegistryChangedNotification</c> — since <see cref="ConnectorBindingRegistryProvider"/>
    /// only checked step-definition expressions, the hook-count CodeLens stayed stale until the
    /// next full rebuild. There is no single "expression" for a hook the way there is for a step
    /// definition, so scope (formatted via <see cref="Documents.BindingScope.ToString"/>) and
    /// order are compared instead — the two hook properties that affect what actually fires.
    /// <see cref="ProjectBinding.Error"/> was added to this signature for the same reason
    /// <see cref="HasExpressionChanges"/>'s remarks give: a hook transitioning valid⇄invalid
    /// (e.g. losing/gaining a required <c>static</c> modifier for a non-scenario-scoped hook
    /// type) changes whether it actually fires, with no scope/order text touched at all.
    /// </remarks>
    public static bool HasHookChanges(
        ProjectBindingRegistry before, ProjectBindingRegistry after, string sourceFile)
    {
        static string Key(ProjectHookBinding b) =>
            $"{b.HookType}|{b.Implementation.Method}|{string.Join(",", b.Implementation.ParameterTypes)}";

        static string Signature(ProjectHookBinding b) =>
            $"{b.Scope?.ToString() ?? string.Empty}|{b.HookOrder}|{b.Error}|{b.Unresolved}";

        bool OwnedByFile(ProjectHookBinding b) =>
            IsSameSourceFile(b.Implementation.SourceLocation?.SourceFile, sourceFile);

        static Dictionary<string, List<string>> GroupSignaturesByKey(IEnumerable<ProjectHookBinding> bindings) =>
            bindings.GroupBy(Key).ToDictionary(
                g => g.Key,
                g => g.Select(Signature).OrderBy(s => s, StringComparer.Ordinal).ToList());

        var beforeByKey = GroupSignaturesByKey(before.Hooks.Where(OwnedByFile));
        var afterByKey  = GroupSignaturesByKey(after.Hooks.Where(OwnedByFile));

        if (beforeByKey.Count != afterByKey.Count)
            return true;

        foreach (var entry in beforeByKey)
        {
            if (!afterByKey.TryGetValue(entry.Key, out var newSignatures) || !newSignatures.SequenceEqual(entry.Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Compares two source-file paths for identity. Delegates to <see cref="PathUtils.IsSamePath"/>,
    /// which is the single normalization/comparison rule shared with every other "is this the same
    /// file?" site in the server — the CodeLens handlers, <see cref="BindingLocationMatcher"/> and
    /// the workspace scope manager must all use it: separately maintained copies diverged subtly, which caused duplicate
    /// bindings and mismatched usage counts.
    /// </summary>
    internal static bool IsSameSourceFile(string? sourceFile, string targetFullName) =>
        PathUtils.IsSamePath(sourceFile, targetFullName);

    /// <summary>
    /// Returns whether this registry already has at least one step-definition or hook binding whose
    /// source location points at <paramref name="filePath"/>. Used to distinguish "this file was
    /// already reconciled" from "a connector run merely happened for its project".
    /// </summary>
    public bool HasAnyBindingFor(string filePath)
    {
        return StepDefinitions.Any(b => IsSameSourceFile(b.Implementation.SourceLocation?.SourceFile, filePath)) ||
            Hooks.Any(b => IsSameSourceFile(b.Implementation.SourceLocation?.SourceFile, filePath));
    }

    /// <summary>
    /// Finds the first step-definition binding whose source location covers
    /// <paramref name="location"/> (same file, line within leeway — see
    /// <see cref="BindingLocationMatcher.CoversQuery"/>). When the binding was syntax-discovered
    /// (<see cref="ProjectStepDefinitionBinding.AttributeSourceLine"/> is set), uses the exact
    /// attribute line for matching; otherwise falls back to a heuristic line window to account
    /// for attributes above the method declaration.
    /// Returns <see langword="null"/> when no binding matches.
    /// </summary>
    public ProjectStepDefinitionBinding? FindBindingAtLocation(SourceLocation location)
    {
        return StepDefinitions
            .FirstOrDefault(b => b.Implementation.SourceLocation != null &&
                BindingLocationMatcher.CoversQuery(b, location));
    }
}
