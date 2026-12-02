using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Pipeline;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Pipeline;

/// <summary>
/// Covers <see cref="ProjectConfigurationChangedHandler"/>: the config generation is advanced before the
/// project's feature files are reconciled.
/// </summary>
public class ProjectConfigurationChangedHandlerTests
{
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly IProjectFeatureFileReconciler _reconciler = Substitute.For<IProjectFeatureFileReconciler>();
    private readonly IProjectConfigGenerations _configGenerations = new ProjectConfigGenerations();

    private ProjectConfigurationChangedHandler CreateSut() => new(_logger, _configGenerations, _reconciler);

    private static LspReqnrollProject CreateProject() => new(
        new ReqnrollProjectLoadedParams
        {
            WorkspaceFolder = "/workspace",
            ProjectFile = "/workspace/proj/My.csproj",
            ProjectFolder = "/workspace/proj",
            OutputAssemblyPath = "/workspace/proj/bin/My.dll",
            TargetFrameworkMoniker = "net10.0"
        },
        Substitute.For<IIdeScope>());

    private static ProjectOwner OwnerOf(LspReqnrollProject project) =>
        new(project.ProjectFullName, project.TargetFrameworkMoniker);

    [Fact]
    public async Task Handle_reconciles_the_changed_projects_feature_files()
    {
        var project = CreateProject();

        await CreateSut().Handle(new ProjectConfigurationChangedNotification(project), CancellationToken.None);

        await _reconciler.Received(1).ReconcileIncrementallyAsync(project, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_bumps_the_changed_projects_config_generation_once()
    {
        var project = CreateProject();

        await CreateSut().Handle(new ProjectConfigurationChangedNotification(project), CancellationToken.None);

        _configGenerations.Current(OwnerOf(project)).Should().Be(1);
    }

    [Fact]
    public async Task Handle_bumps_the_config_generation_before_starting_the_reconcile()
    {
        var project = CreateProject();
        long generationAtReconcile = -1;
        _reconciler.When(r => r.ReconcileIncrementallyAsync(project, Arg.Any<CancellationToken>()))
                   .Do(_ => generationAtReconcile = _configGenerations.Current(OwnerOf(project)));

        await CreateSut().Handle(new ProjectConfigurationChangedNotification(project), CancellationToken.None);

        generationAtReconcile.Should().Be(1, "every derivation the reconcile triggers must read the new generation");
    }

    [Fact]
    public async Task Handling_the_same_notification_twice_reconciles_again_against_the_newest_generation()
    {
        // The observable result of a second handling is the same re-derived state; only the internal
        // generation moves on, which makes any derivation from the first round stale rather than wrong.
        var project = CreateProject();
        var notification = new ProjectConfigurationChangedNotification(project);
        var sut = CreateSut();

        await sut.Handle(notification, CancellationToken.None);
        await sut.Handle(notification, CancellationToken.None);

        await _reconciler.Received(2).ReconcileIncrementallyAsync(project, Arg.Any<CancellationToken>());
        _configGenerations.Current(OwnerOf(project)).Should().Be(2);
    }
}
