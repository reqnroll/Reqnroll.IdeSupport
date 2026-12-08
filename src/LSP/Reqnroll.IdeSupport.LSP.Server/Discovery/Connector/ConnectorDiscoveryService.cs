using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;

/// <summary>
/// Orchestrates one binding-discovery run against a project scope.
/// Invokes the appropriate <see cref="OutProcReqnrollConnector"/> (generic or custom),
/// converts the <see cref="DiscoveryResult"/> into a <see cref="ProjectBindingRegistry"/>
/// via <see cref="BindingImporter"/>, and guards with a hash of the run's inputs (see
/// <see cref="ComputeHash"/>) to suppress no-op re-runs.
/// </summary>
/// <remarks>
/// This service is synchronous and effectively stateless (it keeps one flag, to log the
/// "not a Reqnroll project" skip once rather than on every build); callers run it on a background thread
/// (typically via <see cref="ConnectorBindingRegistryProvider"/>).  Connector construction
/// is delegated to an <see cref="IOutProcConnectorFactory"/> so the selection of generic vs
/// custom connector lives in one place and this orchestrator can be tested with a fake.
/// </remarks>
public sealed class ConnectorDiscoveryService : IConnectorDiscoveryService
{
    private readonly IIdeSupportLogger _logger;
    private readonly IOutProcConnectorFactory _connectorFactory;
    private readonly IFileSystemForIDE _fileSystem;
    private readonly IReqnrollProjectDetector _projectDetector;

    // The one piece of state this service keeps (see the class remarks): whether the
    // "not a Reqnroll project" skip has already been reported for this project, so a solution
    // full of ordinary libraries logs one line each rather than one per build. One instance is
    // created per project by ConnectorBindingRegistryProvider, so an instance field is per-project.
    // Deliberately unsynchronised: a cancelled run overlapping its replacement could race here,
    // and the worst outcome is one duplicate log line.
    private bool _loggedNonReqnrollSkip;

    /// <inheritdoc/>
    public ConnectorRunTelemetry? LastRunTelemetry { get; private set; }

    /// <summary>Initializes a new instance of the <see cref="ConnectorDiscoveryService"/> class.</summary>
    public ConnectorDiscoveryService(IIdeSupportLogger logger, IOutProcConnectorFactory connectorFactory,
        IFileSystemForIDE fileSystem)
        : this(logger, connectorFactory, fileSystem, new ReqnrollProjectDetector(fileSystem))
    {
    }

    /// <summary>
    /// Initializes a new instance whose Reqnroll-test-project gate consults
    /// <paramref name="featureFileLookup"/> for the project's feature files, so linked ones
    /// outside the project folder count.
    /// </summary>
    public ConnectorDiscoveryService(IIdeSupportLogger logger, IOutProcConnectorFactory connectorFactory,
        IFileSystemForIDE fileSystem, IProjectFeatureFileLookup? featureFileLookup)
        : this(logger, connectorFactory, fileSystem, new ReqnrollProjectDetector(fileSystem, featureFileLookup))
    {
    }

    /// <summary>
    /// Initializes a new instance with a caller-supplied Reqnroll-project detector. Used by tests
    /// to substitute the gate that decides whether the connector may run at all.
    /// </summary>
    public ConnectorDiscoveryService(IIdeSupportLogger logger, IOutProcConnectorFactory connectorFactory,
        IFileSystemForIDE fileSystem, IReqnrollProjectDetector projectDetector)
    {
        _logger = logger;
        _connectorFactory = connectorFactory;
        _fileSystem = fileSystem;
        _projectDetector = projectDetector;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs discovery for <paramref name="scope"/>.
    /// </summary>
    /// <returns>
    /// <see cref="ConnectorDiscoveryStatus.Discovered"/> with a new <see cref="ProjectBindingRegistry"/>
    /// and its content hash when discovery succeeds. Otherwise <paramref name="lastGood"/> and
    /// <paramref name="lastHash"/> unchanged, with a status saying why (see
    /// <see cref="IConnectorDiscoveryService.RunDiscovery"/>).
    /// </returns>
    public ConnectorDiscoveryOutcome RunDiscovery(
        IProjectScope scope,
        ProjectBindingRegistry lastGood,
        string lastHash,
        CancellationToken ct)
    {
        // Cleared up front so a run that never reaches the connector (no assembly, hash match,
        // non-Reqnroll project) can't leave the previous run's telemetry to be re-sent.
        LastRunTelemetry = null;
        var assemblyPath = scope.OutputAssemblyPath;

        if (string.IsNullOrEmpty(assemblyPath))
        {
            _logger.LogVerbose($"[{scope.ProjectName}] OutputAssemblyPath not set; skipping discovery.");
            return ConnectorDiscoveryOutcome.Skipped(lastGood, lastHash);
        }

        if (!_fileSystem.File.Exists(assemblyPath))
        {
            _logger.LogInfo($"[{scope.ProjectName}] Output assembly not found (project not yet built?): {assemblyPath}");
            return ConnectorDiscoveryOutcome.Skipped(lastGood, lastHash);
        }

        // Gate the connector on the project actually being a Reqnroll *test* project -- one that
        // uses Reqnroll and owns at least one feature file, the same gate the legacy VS
        // extension's DiscoveryInvoker applied.
        // No client filters what it sends -- VS and VS Code report every project in the
        // solution/workspace, Rider every runnable project -- so without this check every ordinary
        // library in the solution got a connector process that loaded its assembly and dependency
        // closure into a runtime only to find no bindings, on every build. Checked after the
        // file-exists check above because one of the detector's signals is Reqnroll.dll sitting
        // next to this output assembly, and before hashing so a non-Reqnroll project does not pay
        // for a full-file hash either.
        if (!_projectDetector.IsReqnrollTestProject(scope))
        {
            if (!_loggedNonReqnrollSkip)
            {
                _loggedNonReqnrollSkip = true;
                _logger.LogInfo(
                    $"[{scope.ProjectName}] Not a Reqnroll test project (it needs a Reqnroll package " +
                    $"reference or a Reqnroll.dll next to {Path.GetFileName(assemblyPath)}, plus at least " +
                    "one feature file of its own); skipping binding discovery. Set " +
                    "'ide.reqnroll.isReqnrollProject' to true in the project's reqnroll.json to override " +
                    "this.");
            }
            else
            {
                _logger.LogVerbose($"[{scope.ProjectName}] Not a Reqnroll test project; skipping binding discovery.");
            }

            return ConnectorDiscoveryOutcome.NotReqnrollProject(lastGood, lastHash);
        }

        var currentHash = ComputeHash(_fileSystem, scope);
        if (currentHash == lastHash)
        {
            _logger.LogVerbose($"[{scope.ProjectName}] Assembly and reqnroll.json unchanged (hash match); skipping discovery.");
            return ConnectorDiscoveryOutcome.Unchanged(lastGood, lastHash);
        }

        ct.ThrowIfCancellationRequested();

        var connector = _connectorFactory.Create(scope);
        var configFilePath = FindConfigFilePath(_fileSystem, scope);

        _logger.LogInfo($"[{scope.ProjectName}] Starting binding discovery: {Path.GetFileName(assemblyPath)}");

        DiscoveryResult result;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            result = connector.RunDiscovery(assemblyPath, configFilePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning($"[{scope.ProjectName}] Connector invocation failed after {DurationFormatter.FormatMilliseconds(sw.Elapsed)}: {ex.Message}");
            return ConnectorDiscoveryOutcome.Failed(lastGood, lastHash, ex.Message);
        }
        sw.Stop();

        // Keep only the whitelisted, path-free subset of the connector's telemetry.
        LastRunTelemetry = ConnectorRunTelemetry.FromConnectorProperties(result.TelemetryProperties);

        ct.ThrowIfCancellationRequested();

        LogWarningsAndErrors(scope, result);

        if (result.IsFailed)
        {
            _logger.LogWarning($"[{scope.ProjectName}] Discovery failed after {DurationFormatter.FormatMilliseconds(sw.Elapsed)}" +
                $"{ConnectorPidSuffix(result)}: {result.ErrorMessage}");
            return ConnectorDiscoveryOutcome.Failed(lastGood, lastHash, result.ErrorMessage);
        }

        var registry = BuildRegistry(scope, result);
        _logger.LogInfo(
            $"[{scope.ProjectName}] Discovery complete in {DurationFormatter.FormatMilliseconds(sw.Elapsed)}" +
            $"{ConnectorPidSuffix(result)}: {registry.StepDefinitions.Length} step definition(s), {registry.Hooks.Length} hook(s).");
        return ConnectorDiscoveryOutcome.Discovered(registry, currentHash);
    }

    // ── Registry building ─────────────────────────────────────────────────────

    private ProjectBindingRegistry BuildRegistry(IProjectScope scope, DiscoveryResult result)
    {
        // A project-scoped resolver, so a source path recorded on the build machine can be remapped
        // onto this one instead of stored as-is. scope.ProjectFolder is the re-rooting
        // target; without it the resolver degrades to a plain existence check.
        var importer = new BindingImporter(result.SourceFiles, result.TypeNames, _logger, _fileSystem,
            new ProjectSourceFileResolver(scope.ProjectFolder, _fileSystem));

        // Parsed once per unique source file (not per step definition) and reused below, since a
        // single binding class typically contributes many step definitions from the same file.
        // Keyed by FileKey, so two spellings of one path (case, separators, "." segments) share one parse.
        var parsedFiles = new Dictionary<FileKey, SyntaxNode>();

        // A compiled binding is only as current as the assembly. After a branch switch
        // with no rebuild, the assembly still describes files the working tree no longer has, and
        // the Roslyn reconcile cannot revisit a file that is gone. A binding whose recorded source
        // path is inside this project's folder and did not resolve is therefore stale and is left
        // out. Paths outside the project folder (a NuGet package, a project reference, a container
        // or CI build) never had local source to begin with, so they are not stale and are kept.
        // A shared project's files sit beside the project folder, not in it, so the
        // workspace folder containing the project is owned too (see GetOwnedSourceRoots).
        var ownedRoots = GetOwnedSourceRoots(scope);
        var staleSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staleBindingCount = 0;
        bool IsStale(string sourceLocation)
        {
            var recordedPath = importer.GetRecordedSourcePath(sourceLocation);
            if (recordedPath == null
                || !ownedRoots.Any(root => PathUtils.IsUnderFolder(recordedPath, root))
                || importer.ResolveSourceFilePath(sourceLocation) != null)
                return false;

            staleSourcePaths.Add(recordedPath);
            staleBindingCount++;
            return true;
        }

        // The runtime registers one binding per [Scope], so an attribute with several scopes arrives as
        // several DTOs. They are imported as one binding per attribute, their scopes reduced together
        // by ScopeNormalizer -- the same reduction Roslyn discovery applies -- so both paths give the
        // consumers the same shape.
        var stepDefinitions = BindingImporter.GroupByAttribute(result.StepDefinitions ?? [])
            .Where(group => !IsStale(group.Binding.SourceLocation))
            .Select(group => {
                var sd = group.Binding;
                // For connector-discovered bindings, backfill the attribute source line and the
                // method identifier's own location from the source file using Roslyn syntax
                // parsing. The attribute line enables exact AST-based matching in
                // FindBindingAtLocation instead of the heuristic line window that was the only
                // option when AttributeSourceLine was null; the method-identifier location
                // replaces the connector's own PDB sequence-point location (which can land a line
                // or more into the method body) with the precise position Roslyn discovery
                // already uses, so CodeLens and other consumers anchor consistently regardless of
                // which discovery path populated the registry.
                //
                // sd.Method is the connector's wire-format reference --
                // "{DeclaringTypeName}.{MethodName}({ParamTypeNames})", e.g. "Steps.SetFirstNumber(Int32)"
                // -- not a bare method name, so it must be stripped down to the bare identifier before
                // comparing against MethodDeclarationSyntax.Identifier.Text below (passing sd.Method
                // straight through makes both backfills silently miss on every real
                // connector-discovered binding, matching only in unit tests whose fixtures use an
                // already-bare name that never occurs in production).
                var root = TryGetParsedRoot(importer, sd.SourceLocation, sd.Method, parsedFiles, _fileSystem, _logger);
                var scenarioBlock = Enum.TryParse<ScenarioBlock>(sd.Type, out var parsed) ? parsed : ScenarioBlock.Unknown;
                var bareMethodName = BindingImporter.ExtractBareMethodName(sd.Method);
                var attrLine = root == null ? null : BindingImporter.TryGetAttributeSourceLine(root, bareMethodName, scenarioBlock, sd.Expression, sd.MethodIdentity);
                var methodLocation = root == null ? null : BindingImporter.TryGetMethodIdentifierLocation(root, bareMethodName, sd.MethodIdentity);

                // The one case worth a warning even when a root parsed successfully: no method
                // declaration by this name was found in it, so the precise identifier location the
                // CodeLens anchor and other consumers need never gets backfilled, and
                // ImportStepDefinition silently falls back to the connector's raw PDB-derived
                // location -- which SourceLocationProvider documents as the first *executable
                // statement* in the method body, not the declaration line (symptom:
                // "N step usages" rendering below the method instead of above it). Root causes seen
                // in practice: the file changed since the last build, a partial class split across
                // files, or an overload sharing the same method name.
                if (root != null && methodLocation == null)
                {
                    _logger.LogWarning(
                        $"[Connector] No method declaration named '{bareMethodName}' (from wire reference " +
                        $"'{sd.Method}') found while re-parsing its source for method-identifier backfill " +
                        $"(source location '{sd.SourceLocation}'); CodeLens/navigation for this binding will " +
                        "anchor on the connector's raw PDB-derived location instead, which can land inside " +
                        "the method body rather than on its declaration line.");
                }

                return importer.ImportStepDefinition(sd, attrLine, methodLocation, group.Scopes);
            })
            .Where(sd => sd is not null)
            .ToList();

        // Hooks get the same method-identifier backfill as step definitions above. Without it they
        // would stay on the raw PDB sequence point -- inside the method body rather than on its
        // declaration -- and skip the source-file resolution the backfill performs on the way.
        // Hooks carry no attribute line (ProjectHookBinding does not model one),
        // so only the identifier location is backfilled here.
        var hooks = BindingImporter.GroupByAttribute(result.Hooks ?? [])
            .Where(group => !IsStale(group.Binding.SourceLocation))
            .Select(group => {
                var h = group.Binding;
                var root = TryGetParsedRoot(importer, h.SourceLocation, h.Method, parsedFiles, _fileSystem, _logger);
                var bareMethodName = BindingImporter.ExtractBareMethodName(h.Method);
                var methodLocation = root == null
                    ? null
                    : BindingImporter.TryGetMethodIdentifierLocation(root, bareMethodName, h.MethodIdentity);

                return importer.ImportHook(h, methodLocation, group.Scopes);
            })
            .Where(h => h is not null)
            .ToList();

        ReportStaleBindings(scope, ownedRoots, staleBindingCount, staleSourcePaths);
        ReportUnresolvedSourceFiles(scope, importer, staleSourcePaths);

        // Use a stable hash of the output path as the project hash so the registry
        // can participate in the version-monotonicity guard in ProjectBindingRegistry.
        var projectHash = scope.OutputAssemblyPath.GetHashCode();
        return new ProjectBindingRegistry(stepDefinitions!, hooks!, projectHash);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns a key for what a connector run reads: the output assembly (path and last-write time)
    /// and the content of the configuration file the connector is given, whose
    /// <c>bindingAssemblies</c> decide which assemblies are searched. Two equal keys mean neither a
    /// rebuild nor a configuration edit has happened.
    /// </summary>
    /// <remarks>
    /// The configuration file is compared by content rather than last-write time, so a rewrite that
    /// leaves it as it was (a branch switched away from and back to, a repeated change notice) does
    /// not start the connector, and a replacement that keeps the old timestamp still does.
    /// </remarks>
    internal static string ComputeHash(IFileSystemForIDE fileSystem, IProjectScope scope)
    {
        var assemblyPath = scope.OutputAssemblyPath;
        string assemblyKey;
        try
        {
            var lastWrite = fileSystem.File.GetLastWriteTimeUtc(assemblyPath);
            assemblyKey = $"{assemblyPath}@{lastWrite.Ticks}";
        }
        catch
        {
            assemblyKey = assemblyPath;
        }

        return $"{assemblyKey}|{HashConfigFile(fileSystem, FindConfigFilePath(fileSystem, scope))}";
    }

    private static string HashConfigFile(IFileSystemForIDE fileSystem, string configFilePath)
    {
        if (configFilePath.Length == 0)
            return string.Empty;

        try
        {
            return Convert.ToHexString(SHA256.HashData(fileSystem.File.ReadAllBytes(configFilePath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held by a writer, or removed since it was found. The key differs from that of the
            // readable file, so the connector runs and reports what it could not read.
            return "unreadable";
        }
    }

    /// Resolves and parses a connector-discovered step definition's source file, parsing each
    /// referenced file at most once per <see cref="BuildRegistry"/> call (<paramref name="parsedFiles"/>
    /// caches the syntax root across step definitions sharing a file). Shared by the attribute-line
    /// and method-identifier-location backfills, both of which need the same parsed root. Logs the
    /// two ways this can fail, at different severities: an unresolvable source file is the expected,
    /// benign case for a reflection-discovered binding from an external plugin assembly whose source
    /// isn't available locally (see <see cref="BindingImporter.ResolveSourceFilePath"/>'s remarks),
    /// so that's verbose-only; a resolved file that fails to parse is unexpected and worth a warning
    /// (once per file, not per step definition, since <paramref name="parsedFiles"/> caches the miss too).
    private static SyntaxNode? TryGetParsedRoot(BindingImporter importer, string? rawSourceLocation,
        string? method, Dictionary<FileKey, SyntaxNode> parsedFiles, IFileSystemForIDE fileSystem,
        IIdeSupportLogger logger)
    {
        var sourceFile = importer.ResolveSourceFilePath(rawSourceLocation);
        if (sourceFile == null)
        {
            logger.LogVerbose(
                $"[Connector] No local source file resolved for '{method}' (source location " +
                $"'{rawSourceLocation}'); method-identifier backfill skipped, using the connector's " +
                "raw PDB-derived location.");
            return null;
        }

        var fileKey = FileKey.FromPath(sourceFile);
        if (!parsedFiles.TryGetValue(fileKey, out var root))
        {
            root = BindingImporter.TryParseSourceFile(sourceFile, fileSystem, logger);
            parsedFiles[fileKey] = root;

            if (root == null)
                logger.LogWarning(
                    $"[Connector] Failed to parse resolved source file '{sourceFile}' for method-identifier " +
                    $"backfill (binding '{method}'); every binding from this file will fall back to the " +
                    "connector's raw PDB-derived location.");
        }

        return root;
    }

    /// <summary>
    /// Returns the folders whose missing source files mark a compiled binding as stale: the project
    /// folder and, when it contains the project folder, the workspace folder the client
    /// reported the project under.
    /// </summary>
    /// <remarks>
    /// The workspace folder is what covers a shared project (<c>.projitems</c>) beside the project
    /// folder, e.g. <c>Quickstart\SharedProject1\Class1.cs</c> next to
    /// <c>Quickstart\ReqnrollQuickstart.Specs\</c>. It is only used when it contains the project
    /// folder (VS Code falls back to its first folder when none does, and to the project file when
    /// none is open) and is not a file-system root, which would claim every path on the drive,
    /// including a CI agent's. A path outside every owned root is kept, as before. The membership
    /// index cannot answer this instead: a deleted file is no longer in it, and after a branch
    /// switch the shared project itself is often gone.
    /// </remarks>
    private static IReadOnlyList<string> GetOwnedSourceRoots(IProjectScope scope)
    {
        var workspaceFolder = (scope as LspReqnrollProject)?.WorkspaceFolder;
        if (string.IsNullOrEmpty(workspaceFolder)
            || IsFileSystemRoot(workspaceFolder)
            || PathUtils.IsSamePath(workspaceFolder, scope.ProjectFolder)
            || !PathUtils.IsUnderFolder(scope.ProjectFolder, workspaceFolder))
            return [scope.ProjectFolder];

        return [scope.ProjectFolder, workspaceFolder];
    }

    private static bool IsFileSystemRoot(string folder)
    {
        // "C:\", "C:", "/" and "\\" all trim to something with no separator left.
        var trimmed = folder.TrimEnd('\\', '/');
        return trimmed.IndexOfAny(['\\', '/']) < 0;
    }

    /// <summary>
    /// Reports, once per discovery run, the compiled bindings left out because their source file
    /// under an owned folder no longer exists.
    /// </summary>
    private void ReportStaleBindings(
        IProjectScope scope, IReadOnlyList<string> ownedRoots, int staleBindingCount, ISet<string> staleSourcePaths)
    {
        if (staleBindingCount == 0)
            return;

        // Warning, not Info: every IDE launches the server at --log-level Warning by default (VS
        // Release, VS Code with trace.server off, Rider outside the dev sandbox), so an Info line
        // would not even reach the server log file for a real user. Neither level reaches an IDE
        // output pane -- the server's app logger has no window/logMessage sink.
        _logger.LogWarning(
            $"[{scope.ProjectName}] Ignored {staleBindingCount} binding(s) in the compiled assembly whose " +
            $"source file no longer exists under '{string.Join("' or '", ownedRoots)}' ({staleSourcePaths.Count} file(s), " +
            $"e.g. '{staleSourcePaths.First()}'). The assembly is older than the working tree, for example " +
            "after a branch switch; rebuild the project to refresh it.");

        foreach (var path in staleSourcePaths)
            _logger.LogVerbose($"[{scope.ProjectName}] Stale binding source path: '{path}'");
    }

    /// <summary>
    /// Reports, once per discovery run, the source paths this run could not place on this machine.
    /// </summary>
    /// <remarks>
    /// This is the "fail loudly" half of the unresolvable-source-path policy. Everything downstream now omits a
    /// navigation target it cannot resolve rather than emitting a dead one, which fixes the wrong
    /// behaviour but is still invisible on its own — a user whose Go To Definition does nothing
    /// needs to be able to find out why. One warning per run naming the count, the example path and
    /// the remedy; the full list at verbose.
    /// </remarks>
    private void ReportUnresolvedSourceFiles(
        IProjectScope scope, BindingImporter importer, ISet<string> staleSourcePaths)
    {
        // Stale paths are reported by ReportStaleBindings; they are not "built somewhere else".
        var unresolved = importer.UnresolvedSourceFiles
            .Where(path => !staleSourcePaths.Contains(path))
            .ToList();
        if (unresolved.Count == 0)
            return;

        _logger.LogWarning(
            $"[{scope.ProjectName}] {unresolved.Count} binding source file(s) recorded in the compiled " +
            $"assembly do not exist on this machine (e.g. '{unresolved.First()}'), and could not be " +
            $"mapped onto '{scope.ProjectFolder}'. This normally means the assembly was built " +
            "somewhere else — a container, a CI agent, another machine, or an external binding " +
            "package. Binding matching, diagnostics and CodeLens counts are unaffected, but Go To " +
            "Definition, hook navigation and inlay hints have no local target for these bindings and " +
            "will do nothing. Rebuilding the project locally resolves it.");

        foreach (var path in unresolved)
            _logger.LogVerbose($"[{scope.ProjectName}] Unresolved binding source path: '{path}'");
    }

    /// <summary>
    /// Renders " (connector pid=&lt;n&gt;)" when the connector process's PID is known, so a reader of
    /// this log can go straight to the matching <c>reqnroll-*-connector-*-{pid}.log</c> file if one
    /// exists — the Connector only writes one when it hit an error or file logging was
    /// explicitly requested (<c>--debug</c>), not for every routine successful run.
    /// </summary>
    private static string ConnectorPidSuffix(DiscoveryResult result) =>
        result.ConnectorProcessId is { } pid ? $" (connector pid={pid})" : "";

    private static string FindConfigFilePath(IFileSystemForIDE fileSystem, IProjectScope scope)
    {
        // Search standard Reqnroll/SpecFlow config file names relative to the project folder.
        var candidates = new[]
        {
            Path.Combine(scope.ProjectFolder, "reqnroll.json"),
            //Path.Combine(scope.ProjectFolder, "specflow.json"),
            //Path.Combine(scope.ProjectFolder, "app.config")
        };
        return Array.Find(candidates, fileSystem.File.Exists) ?? string.Empty;
    }

    private void LogWarningsAndErrors(IProjectScope scope, DiscoveryResult result)
    {
        if (result.Warnings is not null)
            foreach (var w in result.Warnings)
                _logger.LogWarning($"[{scope.ProjectName}] {w}");

        if (result.GenericBindingErrors is not null)
            foreach (var e in result.GenericBindingErrors)
                _logger.LogWarning($"[{scope.ProjectName}] Binding error: {e}");
    }
}
