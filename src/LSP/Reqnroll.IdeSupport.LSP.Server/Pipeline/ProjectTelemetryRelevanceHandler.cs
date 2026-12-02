using MediatR;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Re-checks a project's <see cref="IProjectTelemetryRelevance"/> state whenever its binding
/// registry changes or its membership changes. A full replacement follows a build and the arrival of
/// the project's membership baseline; a patch follows a Roslyn parse; a membership delta can add files.
/// Each of these can give the project its first Reqnroll signal.
/// </summary>
public sealed class ProjectTelemetryRelevanceHandler :
    INotificationHandler<BindingRegistryReplacedNotification>,
    INotificationHandler<BindingRegistryPatchedNotification>,
    INotificationHandler<ProjectMembershipDeltaAppliedNotification>
{
    private readonly IProjectTelemetryRelevance _relevance;

    /// <summary>Initializes a new instance of the <see cref="ProjectTelemetryRelevanceHandler"/> class.</summary>
    public ProjectTelemetryRelevanceHandler(IProjectTelemetryRelevance relevance)
    {
        _relevance = relevance;
    }

    /// <inheritdoc/>
    public Task Handle(BindingRegistryReplacedNotification notification, CancellationToken cancellationToken)
    {
        _relevance.Evaluate(notification.Project);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task Handle(BindingRegistryPatchedNotification notification, CancellationToken cancellationToken)
    {
        _relevance.Evaluate(notification.Project);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task Handle(ProjectMembershipDeltaAppliedNotification notification, CancellationToken cancellationToken)
    {
        _relevance.Evaluate(notification.Project);
        return Task.CompletedTask;
    }
}
