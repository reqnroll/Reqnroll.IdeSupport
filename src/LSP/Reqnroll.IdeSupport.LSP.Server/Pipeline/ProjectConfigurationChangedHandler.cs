using MediatR;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Handles <see cref="ProjectConfigurationChangedNotification"/>: advances the project's config
/// generation, then has <see cref="IProjectFeatureFileReconciler"/> re-derive all of the project's
/// feature files.
/// </summary>
/// <remarks>
/// A project's configuration decides how all of its feature files parse, including closed ones and
/// linked ones outside the project folder. The reconciler selects exactly that set: open files by owning
/// project, closed files by a debounced rescan.
/// </remarks>
public sealed class ProjectConfigurationChangedHandler : INotificationHandler<ProjectConfigurationChangedNotification>
{
    private readonly IIdeSupportLogger _logger;
    private readonly IProjectConfigGenerations _configGenerations;
    private readonly IProjectFeatureFileReconciler _featureFileReconciler;

    /// <summary>Initializes a new instance of the <see cref="ProjectConfigurationChangedHandler"/> class.</summary>
    public ProjectConfigurationChangedHandler(
        IIdeSupportLogger logger,
        IProjectConfigGenerations configGenerations,
        IProjectFeatureFileReconciler featureFileReconciler)
    {
        _logger = logger;
        _configGenerations = configGenerations;
        _featureFileReconciler = featureFileReconciler;
    }

    /// <summary>Advances the project's config generation and reconciles its feature files.</summary>
    public async Task Handle(ProjectConfigurationChangedNotification notification, CancellationToken cancellationToken)
    {
        var project = notification.Project;
        _logger.LogInfo($"Configuration of project '{project.ProjectName}' changed — reconciling its feature files.");

        // Bumped before the reconcile starts, so every derivation it triggers reads the new generation.
        _configGenerations.Bump(new ProjectOwner(project.ProjectFullName, project.TargetFrameworkMoniker));
        await _featureFileReconciler.ReconcileIncrementallyAsync(project, cancellationToken).ConfigureAwait(false);
    }
}
