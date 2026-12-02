using MediatR;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Cause: an incremental <c>reqnroll/projectFiles</c> delta was applied to <see cref="Project"/>'s
/// membership. Files may have joined or left the project, and an already-open buffer may have changed
/// owner (for example a Solution Explorer rename, whose <c>didClose</c>/<c>didOpen</c> usually reaches
/// the server before the delta does).
/// </summary>
/// <remarks>
/// <para>
/// Published only by <see cref="Workspace.MembershipIndex"/>, once per applied delta, after the index has
/// been updated. <see cref="RemovedBindingPaths"/> lists the binding-role <c>.cs</c> files the delta removed
/// (empty when it removed none). The binding registry has not been touched yet: the handler that purges
/// those files' bindings does so itself, and then reconciles the project's feature files, in that order
/// within one handler, so no ordering between notifications is relied on.
/// </para>
/// <para>
/// Visual Studio never sends <c>workspace/didChangeWatchedFiles</c> for a binding-file deletion, so this is
/// the only way such a removal reaches the server from Visual Studio.
/// </para>
/// <para>
/// <b>Consumers must be idempotent:</b> handling the same notification twice leaves the same observable
/// state as handling it once. Purging an already-purged file's bindings is a no-op.
/// </para>
/// </remarks>
public sealed record ProjectMembershipDeltaAppliedNotification(
    LspReqnrollProject Project,
    IReadOnlyCollection<string> RemovedBindingPaths) : INotification;
