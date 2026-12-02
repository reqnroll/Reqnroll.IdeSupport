using MediatR;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Cause: a complete <c>reqnroll/projectFiles</c> baseline replaced <see cref="Project"/>'s membership,
/// so the server now knows exactly which feature and binding files belong to it.
/// </summary>
/// <remarks>
/// <para>
/// Published by <see cref="Workspace.MembershipIndex"/> when the baseline arrives for a project that is
/// already registered, and by <see cref="Workspace.LspWorkspaceScopeManager"/> when the baseline arrived
/// first and the project's <c>reqnroll/projectLoaded</c> registration follows. The binding registry is
/// not changed by a baseline.
/// </para>
/// <para>
/// Anything derived before the baseline was derived with incomplete ownership: <c>.cs</c> buffers synced
/// while the project had no known owner were never patched into its registry, and closed feature files
/// were found by a folder glob instead of the index. Handlers redo that work.
/// </para>
/// <para>
/// <b>Consumers must be idempotent:</b> handling the same notification twice leaves the same observable
/// state as handling it once.
/// </para>
/// </remarks>
public sealed record ProjectMembershipBaselineReceivedNotification(LspReqnrollProject Project) : INotification;
