namespace Reqnroll.IdeSupport.LSP.Core.Workspace;

/// <summary>
/// Identifies a (project, TFM) combination in the membership index.
/// Phase 1 matches on <see cref="ProjectFile"/> only; <see cref="Tfm"/> is stored for a
/// future per-TFM keying follow-up.
/// </summary>
/// <remarks>
/// Equality compares both components with <see cref="StringComparer.OrdinalIgnoreCase"/>, matching
/// the case-insensitive file-path map the keys live in and the case-insensitive lookup that resolves
/// a key back to its project.
/// </remarks>
public readonly record struct ProjectKey(string ProjectFile, string Tfm)
{
    /// <summary>Compares both components ordinally, ignoring case.</summary>
    public bool Equals(ProjectKey other) =>
        StringComparer.OrdinalIgnoreCase.Equals(ProjectFile, other.ProjectFile) &&
        StringComparer.OrdinalIgnoreCase.Equals(Tfm, other.Tfm);

    /// <summary>Hashes both components ordinally, ignoring case, consistent with <see cref="Equals(ProjectKey)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return StringComparer.OrdinalIgnoreCase.GetHashCode(ProjectFile ?? string.Empty) * 397
                   ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Tfm ?? string.Empty);
        }
    }
}
