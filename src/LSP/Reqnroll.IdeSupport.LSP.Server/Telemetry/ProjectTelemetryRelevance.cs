using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Telemetry;

/// <summary>Whether project-scoped telemetry may be sent for a project.</summary>
public enum ProjectTelemetryState
{
    /// <summary>No Reqnroll signal yet, and the project's membership baseline has not arrived.</summary>
    Unknown,

    /// <summary>No Reqnroll signal, with the membership baseline in hand (or the setting says no).</summary>
    No,

    /// <summary>The project uses Reqnroll, owns a feature file, or has a binding.</summary>
    Yes,
}

/// <summary>
/// Decides, per project, whether project-scoped telemetry (<c>Project.Opened</c> and the Roslyn
/// <c>Project.Discovery.Executed</c>) may be sent, and sends <c>Project.Opened</c> once, when a
/// project first becomes <see cref="ProjectTelemetryState.Yes"/>.
/// </summary>
public interface IProjectTelemetryRelevance
{
    /// <summary>
    /// Re-checks <paramref name="project"/>, sends <c>Project.Opened</c> if this is its first
    /// <see cref="ProjectTelemetryState.Yes"/>, and returns the new state.
    /// </summary>
    ProjectTelemetryState Evaluate(LspReqnrollProject project);
}

/// <summary>
/// Production <see cref="IProjectTelemetryRelevance"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every client reports every project it knows about, so without this a solution with one
/// Reqnroll project and forty ordinary ones sent forty-one <c>Project.Opened</c> events, and a
/// Roslyn discovery event for every <c>.cs</c> open or edit in any of them. The client-side
/// session gate (<see cref="ReqnrollProjectPresenceNotifier"/>) cannot help there: once one
/// project uses Reqnroll, the whole session's telemetry flows.
/// </para>
/// <para>
/// A project counts (<see cref="ProjectTelemetryState.Yes"/>) when any of these hold:
/// </para>
/// <list type="number">
/// <item><description>It uses Reqnroll, by the same rule as the session gate: a Reqnroll package
/// reference or <c>Reqnroll.dll</c> in its output folder (<see cref="ReqnrollProjectDetector"/>
/// without its feature-file half).</description></item>
/// <item><description>It owns at least one feature file, per its membership baseline.</description></item>
/// <item><description>Its binding registry holds at least one step definition or hook.</description></item>
/// </list>
/// <para>
/// <c>ide.reqnroll.isReqnrollProject</c> in the project's <c>reqnroll.json</c> overrides all
/// three, in both directions.
/// </para>
/// <para>
/// Unlike the connector gate, an unknown answer does not count as yes: a skipped discovery run
/// costs the user bindings, but a held-back telemetry event costs nothing, and the event is sent
/// as soon as the answer becomes yes. A project is checked when it is first reported, whenever
/// its binding registry is replaced or patched (which covers the baseline arriving, a build, and
/// a Roslyn parse finding a binding), and by <see cref="Discovery.Roslyn.CSharpBindingDiscoveryService"/>
/// right before it reports a parse.
/// </para>
/// <para>
/// A project that later turns to <see cref="ProjectTelemetryState.No"/> (the setting is changed
/// to <see langword="false"/>) stops sending Roslyn discovery events. Its <c>Project.Opened</c>
/// has already been sent and is not repeated if it turns back to yes.
/// </para>
/// </remarks>
public sealed class ProjectTelemetryRelevance : IProjectTelemetryRelevance
{
    private readonly IReqnrollProjectDetector _usageDetector;
    private readonly IProjectFeatureFileLookup _featureFileLookup;
    private readonly ILspTelemetryService? _telemetryService;
    private readonly IIdeSupportLogger _logger;

    private readonly ConcurrentDictionary<LspReqnrollProject, ProjectTelemetryState> _states =
        new(ReferenceEqualityComparer.Instance);

    private readonly ConcurrentDictionary<LspReqnrollProject, byte> _openedSent =
        new(ReferenceEqualityComparer.Instance);

    private readonly ConcurrentDictionary<LspReqnrollProject, byte> _loaded =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Initializes a new instance of the <see cref="ProjectTelemetryRelevance"/> class.</summary>
    public ProjectTelemetryRelevance(
        ILspWorkspaceScopeManager scopeManager,
        IFileSystemForIDE fileSystem,
        IIdeSupportLogger logger,
        ILspTelemetryService? telemetryService = null)
        : this(scopeManager, new ReqnrollProjectDetector(fileSystem),
            new MembershipIndexFeatureFileLookup(scopeManager), logger, telemetryService)
    {
    }

    /// <summary>Test seam: supplies the usage detector and the feature-file lookup.</summary>
    internal ProjectTelemetryRelevance(
        ILspWorkspaceScopeManager scopeManager,
        IReqnrollProjectDetector usageDetector,
        IProjectFeatureFileLookup featureFileLookup,
        IIdeSupportLogger logger,
        ILspTelemetryService? telemetryService = null)
    {
        _usageDetector = usageDetector;
        _featureFileLookup = featureFileLookup;
        _logger = logger;
        _telemetryService = telemetryService;

        scopeManager.ProjectDiscovered += OnProjectDiscovered;
        scopeManager.ProjectRemoved += OnProjectRemoved;
    }

    /// <summary>The last state computed for <paramref name="project"/>, without re-checking it.</summary>
    public ProjectTelemetryState GetState(LspReqnrollProject project) =>
        _states.TryGetValue(project, out var state) ? state : ProjectTelemetryState.Unknown;

    /// <inheritdoc/>
    public ProjectTelemetryState Evaluate(LspReqnrollProject project)
    {
        // A registry notification can still be in flight when its project is unloaded; checking
        // the old instance then would keep it in memory and could report it as opened.
        if (!_loaded.ContainsKey(project))
            return ProjectTelemetryState.Unknown;

        ProjectTelemetryState state;
        try
        {
            state = Compute(project);
        }
        catch (Exception ex)
        {
            // The check reads the project's configuration and probes its output folder; a failure
            // there must not break the caller, and the next registry change retries.
            _logger.LogVerbose($"Telemetry relevance check failed for '{project.ProjectName}': {ex.Message}");
            return GetState(project);
        }

        var previous = GetState(project);
        _states[project] = state;
        if (state != previous)
            _logger.LogVerbose($"Telemetry relevance for '{project.ProjectName}': {previous} -> {state}");

        if (state == ProjectTelemetryState.Yes && _openedSent.TryAdd(project, 0))
            SendProjectOpened(project);

        return state;
    }

    private ProjectTelemetryState Compute(LspReqnrollProject project)
    {
        var configured = project.GetIdeSupportConfiguration()?.Reqnroll?.IsReqnrollProject;
        if (configured.HasValue)
            return configured.Value ? ProjectTelemetryState.Yes : ProjectTelemetryState.No;

        if (_usageDetector.IsReqnrollTestProject(project))
            return ProjectTelemetryState.Yes;

        var hasFeatureFiles = _featureFileLookup.HasFeatureFiles(project);
        if (hasFeatureFiles == true || HasBindings(project))
            return ProjectTelemetryState.Yes;

        return hasFeatureFiles == false ? ProjectTelemetryState.No : ProjectTelemetryState.Unknown;
    }

    private static bool HasBindings(LspReqnrollProject project) =>
        project.Properties.TryGetValue(typeof(ConnectorBindingRegistryProvider), out var obj)
        && obj is ConnectorBindingRegistryProvider { Current: var registry }
        && (registry.StepDefinitions.Length > 0 || registry.Hooks.Length > 0);

    private void SendProjectOpened(LspReqnrollProject project)
    {
        _telemetryService?.SendEvent(TelemetryEvents.ProjectOpened, new()
        {
            // Null means the membership baseline has not arrived yet, not zero feature files.
            ["FeatureFileCount"] = _featureFileLookup.CountFeatureFiles(project),
            // The cross-IDE project profile. The Reqnroll version arrives on the first connector
            // Project.Discovery.Executed event, which reports it authoritatively.
            ["ProjectTargetFramework"] = project.TargetFrameworkMonikers,
            ["ProgrammingLanguage"] = ProjectProfileTelemetry.GetProgrammingLanguage(project.ProjectFullName),
        });
    }

    private void OnProjectDiscovered(LspReqnrollProject project)
    {
        _loaded.TryAdd(project, 0);
        Evaluate(project);
    }

    private void OnProjectRemoved(LspReqnrollProject project)
    {
        _loaded.TryRemove(project, out _);
        // A project that is unloaded and loaded again is a new instance, and is reported as
        // opened again, as it was before this gate existed.
        _states.TryRemove(project, out _);
        _openedSent.TryRemove(project, out _);
    }
}
