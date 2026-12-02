using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.LSP.Core.Workspace;

/// <summary>
/// Identifies a (project, TFM) combination in the membership index.
/// Phase 1 matches on <see cref="ProjectFile"/> only; <see cref="Tfm"/> is stored for a
/// future per-TFM keying follow-up.
/// </summary>
/// <remarks>
/// Equality compares <see cref="ProjectFile"/> by its <see cref="FileKey"/> and <see cref="Tfm"/>
/// with <see cref="StringComparer.OrdinalIgnoreCase"/>, so every spelling of one project file names
/// one key, and the lookup that resolves a key back to its project can compare
/// <see cref="ProjectFileKey"/> instead of re-deriving the rule.
/// </remarks>
public readonly record struct ProjectKey(string ProjectFile, string Tfm)
{
    /// <summary>The project file path, as supplied.</summary>
    /// <remarks>Get-only, so a <c>with</c> expression cannot change it out from under <see cref="ProjectFileKey"/>.</remarks>
    public string ProjectFile { get; } = ProjectFile;

    /// <summary>The <see cref="FileKey"/> of <see cref="ProjectFile"/>, built once at construction.</summary>
    public FileKey ProjectFileKey { get; } = FileKey.FromPath(ProjectFile);

    /// <summary>Compares the project files by <see cref="FileKey"/> and the TFMs ordinally, ignoring case.</summary>
    public bool Equals(ProjectKey other) =>
        ProjectFileKey.Equals(other.ProjectFileKey) &&
        StringComparer.OrdinalIgnoreCase.Equals(Tfm, other.Tfm);

    /// <summary>Hashes both components ordinally, ignoring case, consistent with <see cref="Equals(ProjectKey)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return ProjectFileKey.GetHashCode() * 397
                   ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Tfm ?? string.Empty);
        }
    }
}
