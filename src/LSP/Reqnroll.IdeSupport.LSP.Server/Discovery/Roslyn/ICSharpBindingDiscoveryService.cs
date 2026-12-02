using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;

/// <summary>
/// Applies an immediate, source-level (Roslyn) binding update for a single <c>.cs</c> file,
/// patching the owning project's binding registry so step matches update as the user types —
/// before any build. See <see cref="CSharpBindingDiscoveryService"/> (Roslyn/C# source-level
/// binding discovery).
/// </summary>
public interface ICSharpBindingDiscoveryService
{
    /// <summary>
    /// Re-discovers the bindings declared in <paramref name="text"/> (the current contents of the
    /// <c>.cs</c> document at <paramref name="uri"/>) and replaces that file's entries in its
    /// project's binding registry. No-ops when the document has no owning project or the project
    /// has no binding provider yet.
    /// <param name="isOpen"><see langword="true"/> when triggered by a <c>textDocument/didOpen</c>
    /// event; <see langword="false"/> when triggered by <c>textDocument/didChange</c>. Used for
    /// telemetry to distinguish <c>csOpen</c> from <c>csEdit</c> trigger contexts.</param>
    /// </summary>
    Task UpdateFromSourceAsync(DocumentUri uri, string text, bool isOpen, CancellationToken cancellationToken);

    /// <summary>
    /// Applies a Roslyn source-level binding update for a single <c>.cs</c> file, targeting
    /// a specific project directly — bypassing the membership-index owner resolution.
    /// Used by <see cref="BindingRegistryChangedHandler.RediscoverCsFilesAsync"/> (startup
    /// full-replacement reconciliation, when the baseline may not have arrived yet).
    /// </summary>
    /// <param name="notify">
    /// Passed straight through to <see cref="Registry.ConnectorBindingRegistryProvider.ApplyRoslynFileUpdateAsync"/>
    /// — see its remarks. <see cref="BindingRegistryChangedHandler.RediscoverCsFilesAsync"/> passes
    /// <see langword="false"/> since its caller already reparses and notifies unconditionally right
    /// after it returns; every other caller keeps the default.
    /// </param>
    Task UpdateFromSourceForProjectAsync(
        LspReqnrollProject project, string filePath, string text, CancellationToken cancellationToken,
        bool notify = true);

    /// <summary>
    /// Removes all bindings declared in the <c>.cs</c> file at <paramref name="uri"/> from every
    /// owning project's binding registry.  Called when the file is deleted on disk so the registry
    /// does not retain stale step-definition entries.
    /// </summary>
    Task RemoveFileAsync(DocumentUri uri, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the bindings declared in each of <paramref name="filePaths"/> from
    /// <paramref name="owner"/>'s registry and from every project that consumes them (see
    /// <see cref="BindingSourceConsumers"/>), without raising any registry-change event. Used
    /// for binding files a <c>reqnroll/projectFiles</c> delta removed: the membership index has
    /// already dropped them, so the owner is given rather than resolved.
    /// </summary>
    /// <returns>
    /// The consuming projects (other than <paramref name="owner"/>) that were purged, each once.
    /// The caller reconciles <paramref name="owner"/> and these projects once all files are purged.
    /// </returns>
    /// <remarks>
    /// A failure to purge one file from one project is logged and the remaining work continues.
    /// </remarks>
    Task<IReadOnlyList<LspReqnrollProject>> RemoveFilesFromProjectAsync(
        LspReqnrollProject owner, IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken);
}
