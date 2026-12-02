#nullable enable

using System;

namespace Reqnroll.IdeSupport.LSP.Core.Matching;

/// <summary>
/// Identifies the project that owns a feature-file binding match set.
/// Used as the project dimension of <see cref="MatchSetKey"/>.
/// </summary>
/// <remarks>
/// Equality compares <see cref="ProjectFile"/> and <see cref="Tfm"/> with
/// <see cref="StringComparer.OrdinalIgnoreCase"/>, the same rule the project-wide sweeps and filters
/// use, so a project path that reaches the server with different casing still names one owner. The
/// strings are kept as supplied so logs and display names show the original casing.
/// </remarks>
public readonly record struct ProjectOwner(string ProjectFile, string Tfm)
{
    /// <summary>Sentinel used when the owning project is not yet known (e.g. no baseline received).</summary>
    public static readonly ProjectOwner Unknown = new(string.Empty, string.Empty);

    /// <summary>Gets whether the owning project has been identified (a non-empty <see cref="ProjectFile"/>).</summary>
    public bool IsKnown => !string.IsNullOrEmpty(ProjectFile);

    /// <summary>Compares both components ordinally, ignoring case.</summary>
    public bool Equals(ProjectOwner other) =>
        StringComparer.OrdinalIgnoreCase.Equals(ProjectFile, other.ProjectFile) &&
        StringComparer.OrdinalIgnoreCase.Equals(Tfm, other.Tfm);

    /// <summary>Hashes both components ordinally, ignoring case, consistent with <see cref="Equals(ProjectOwner)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return StringComparer.OrdinalIgnoreCase.GetHashCode(ProjectFile ?? string.Empty) * 397
                   ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Tfm ?? string.Empty);
        }
    }
}
