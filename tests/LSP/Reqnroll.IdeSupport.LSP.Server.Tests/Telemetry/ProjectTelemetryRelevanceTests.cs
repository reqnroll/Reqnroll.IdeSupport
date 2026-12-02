using MediatR;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Telemetry;

/// <summary>
/// Drives <see cref="ProjectTelemetryRelevance"/> through a real <see cref="LspWorkspaceScopeManager"/>
/// and membership index, with only the "uses Reqnroll" detector substituted.
/// </summary>
public class ProjectTelemetryRelevanceTests : IDisposable
{
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly IReqnrollProjectDetector _usageDetector = Substitute.For<IReqnrollProjectDetector>();
    private readonly ILspTelemetryService _telemetry = Substitute.For<ILspTelemetryService>();
    private readonly LspWorkspaceScopeManager _scopeManager;
    private readonly ProjectTelemetryRelevance _sut;
    private readonly List<LspReqnrollProject> _discovered = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PTRTests_" + Guid.NewGuid().ToString("N"));

    public ProjectTelemetryRelevanceTests()
    {
        Directory.CreateDirectory(_root);
        _scopeManager = new LspWorkspaceScopeManager(new LspIdeScope(_logger), _logger, Substitute.For<IMediator>());
        _sut = new ProjectTelemetryRelevance(
            _scopeManager, _usageDetector, new MembershipIndexFeatureFileLookup(_scopeManager), _logger, _telemetry);
        _scopeManager.ProjectDiscovered += _discovered.Add;
    }

    public void Dispose()
    {
        _scopeManager.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string ProjectFile(string name = "Proj.csproj") => Path.Combine(_root, name);

    private async Task<LspReqnrollProject> LoadProjectAsync(string name = "Proj.csproj")
    {
        await _scopeManager.HandleProjectLoadedAsync(new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder = _root,
            ProjectFile = ProjectFile(name),
            ProjectFolder = _root,
            OutputAssemblyPath = Path.Combine(_root, "bin", "Debug", "Proj.dll"),
            TargetFrameworkMoniker = ".NETCoreApp,Version=v8.0",
        }, CancellationToken.None);
        return _discovered[^1];
    }

    private Task SendBaselineAsync(params string[] featureFiles) =>
        _scopeManager.HandleProjectFilesAsync(new ReqnrollProjectFilesParams
        {
            ProjectFile = ProjectFile(),
            TargetFrameworkMoniker = ".NETCoreApp,Version=v8.0",
            Kind = ProjectFilesKind.Baseline,
            Files =
            [
                new ProjectFileEntry { Path = Path.Combine(_root, "Class1.cs"), Role = ProjectFileRole.Binding, Added = true },
                .. featureFiles.Select(f => new ProjectFileEntry
                    { Path = Path.Combine(_root, f), Role = ProjectFileRole.Feature, Added = true }),
            ],
        }, CancellationToken.None);

    private void GivenIsReqnrollProjectSetting(bool value) =>
        File.WriteAllText(Path.Combine(_root, "reqnroll.json"), $$"""
            { "ide": { "reqnroll": { "isReqnrollProject": {{(value ? "true" : "false")}} } } }
            """);

    private void ProjectOpenedSent(int times) =>
        _telemetry.Received(times).SendEvent(TelemetryEvents.ProjectOpened, Arg.Any<Dictionary<string, object?>>());

    // ── Unknown / No ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_project_with_no_signal_and_no_baseline_is_Unknown_and_sends_nothing()
    {
        var project = await LoadProjectAsync();

        _sut.GetState(project).Should().Be(ProjectTelemetryState.Unknown);
        ProjectOpenedSent(0);
    }

    [Fact]
    public async Task A_project_whose_baseline_has_no_feature_files_is_No_and_sends_nothing()
    {
        var project = await LoadProjectAsync();
        await SendBaselineAsync();

        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.No);
        ProjectOpenedSent(0);
    }

    // ── Yes ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_project_that_uses_Reqnroll_sends_Project_Opened_when_it_is_reported()
    {
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);

        var project = await LoadProjectAsync();

        _sut.GetState(project).Should().Be(ProjectTelemetryState.Yes);
        _telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectOpened,
            Arg.Is<Dictionary<string, object?>>(p =>
                p["FeatureFileCount"] == null &&
                ".NETCoreApp,Version=v8.0".Equals(p["ProjectTargetFramework"]) &&
                "CSharp".Equals(p["ProgrammingLanguage"]) &&
                p.Keys.Count == 3));
    }

    [Theory]
    [InlineData("Proj.vbproj", "VB")]
    [InlineData("Proj.fsproj", "FSharp")]
    public async Task Project_Opened_carries_the_programming_language(string projectFileName, string expectedLanguage)
    {
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);

        await LoadProjectAsync(projectFileName);

        _telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectOpened,
            Arg.Is<Dictionary<string, object?>>(p => expectedLanguage.Equals(p["ProgrammingLanguage"])));
    }

    [Fact]
    public async Task A_project_becomes_Yes_when_its_baseline_arrives_with_a_feature_file()
    {
        var project = await LoadProjectAsync();
        ProjectOpenedSent(0);

        await SendBaselineAsync("Calculator.feature");
        // Stands in for ProjectTelemetryRelevanceHandler: the baseline publishes
        // ProjectMembershipBaselineReceivedNotification, which this test's substitute mediator swallows.
        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.Yes);

        _telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectOpened,
            Arg.Is<Dictionary<string, object?>>(p => 1.Equals(p["FeatureFileCount"])));
    }

    [Fact]
    public async Task A_project_becomes_Yes_when_its_registry_gets_a_binding()
    {
        var project = await LoadProjectAsync();
        await SendBaselineAsync();
        using var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.No);

        var roslyn = new CSharpBindingDiscoveryService(_scopeManager, _logger, new CSharpFileTextCache());
        await roslyn.UpdateFromSourceForProjectAsync(project, Path.Combine(_root, "Steps.cs"), """
            [Reqnroll.Binding] public class S { [Reqnroll.Given("x")] public void A() { } }
            """, CancellationToken.None, notify: false);

        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.Yes);
        ProjectOpenedSent(1);
    }

    [Fact]
    public async Task Project_Opened_is_sent_once_however_often_the_project_is_checked_or_re_sent()
    {
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);
        var project = await LoadProjectAsync();

        _sut.Evaluate(project);
        _sut.Evaluate(project);
        await LoadProjectAsync();

        ProjectOpenedSent(1);
    }

    [Fact]
    public async Task A_project_unloaded_and_loaded_again_is_reported_again()
    {
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);
        await LoadProjectAsync();

        await _scopeManager.HandleProjectUnloadedAsync(
            new ReqnrollProjectUnloadedParams { ProjectFile = ProjectFile() },
            CancellationToken.None);
        await LoadProjectAsync();

        ProjectOpenedSent(2);
    }

    [Fact]
    public async Task A_check_that_arrives_after_the_project_was_unloaded_does_nothing()
    {
        var project = await LoadProjectAsync();
        await _scopeManager.HandleProjectUnloadedAsync(
            new ReqnrollProjectUnloadedParams { ProjectFile = ProjectFile() },
            CancellationToken.None);
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);

        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.Unknown);
        _sut.GetState(project).Should().Be(ProjectTelemetryState.Unknown);
        ProjectOpenedSent(0);
    }

    // ── Setting override ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_setting_set_to_true_makes_a_project_with_no_signal_Yes()
    {
        GivenIsReqnrollProjectSetting(true);

        var project = await LoadProjectAsync();

        _sut.GetState(project).Should().Be(ProjectTelemetryState.Yes);
        ProjectOpenedSent(1);
    }

    [Fact]
    public async Task The_setting_set_to_false_suppresses_a_project_with_every_signal()
    {
        GivenIsReqnrollProjectSetting(false);
        _usageDetector.IsReqnrollTestProject(Arg.Any<IProjectScope>()).Returns(true);

        var project = await LoadProjectAsync();
        await SendBaselineAsync("Calculator.feature");

        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.No);
        ProjectOpenedSent(0);
    }

    // ── Failures ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_failing_check_keeps_the_previous_state_and_a_later_check_can_still_succeed()
    {
        var project = await LoadProjectAsync();
        _usageDetector.IsReqnrollTestProject(project).Returns(_ => throw new IOException("locked"), _ => true);

        _sut.Invoking(s => s.Evaluate(project)).Should().NotThrow();
        _sut.GetState(project).Should().Be(ProjectTelemetryState.Unknown);
        ProjectOpenedSent(0);

        _sut.Evaluate(project).Should().Be(ProjectTelemetryState.Yes);
        ProjectOpenedSent(1);
    }

    // ── Handler ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_handler_re_checks_the_project_on_both_registry_notifications()
    {
        var relevance = Substitute.For<IProjectTelemetryRelevance>();
        var handler = new ProjectTelemetryRelevanceHandler(relevance);
        var project = await LoadProjectAsync();

        await handler.Handle(new BindingRegistryReplacedNotification(project), CancellationToken.None);
        await handler.Handle(new BindingRegistryPatchedNotification(project), CancellationToken.None);

        relevance.Received(2).Evaluate(project);
    }
}
