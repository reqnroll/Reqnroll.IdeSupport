using MediatR;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Pipeline;

/// <summary>
/// Cause: <see cref="Project"/>'s effective configuration changed, after its configuration files
/// (<c>reqnroll.json</c> and the other files <c>ConfigurationFiles.WatchedFileNames</c> lists) were
/// reloaded and found to differ.
/// </summary>
/// <remarks>
/// <para>
/// Published by <see cref="Workspace.WatchedFilesHandler"/> on a <c>workspace/didChangeWatchedFiles</c>
/// event for one of those files, and by <see cref="Workspace.LspWorkspaceScopeManager"/> when a
/// <c>reqnroll/projectLoaded</c> re-send shows the configuration changed (the only signal from a client
/// that sends no watched-file events). The configuration can change how every feature file of the
/// project parses, for example <c>language.feature</c>.
/// </para>
/// <para>
/// <b>Consumers must be idempotent:</b> handling the same notification twice leaves the same observable
/// state as handling it once. <see cref="ProjectConfigurationChangedHandler"/> advances the project's
/// config generation on each handling, which is internal and not observable by a client; the
/// re-derived feature-file state is the same.
/// </para>
/// </remarks>
public sealed record ProjectConfigurationChangedNotification(LspReqnrollProject Project) : INotification;
