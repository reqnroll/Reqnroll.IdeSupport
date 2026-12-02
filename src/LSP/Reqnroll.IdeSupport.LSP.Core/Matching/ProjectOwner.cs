#nullable enable

using System;
using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.LSP.Core.Matching;

/// <summary>
/// Identifies the project that owns a feature-file binding match set.
/// Used as the project dimension of <see cref="MatchSetKey"/>.
/// </summary>
/// <remarks>
/// Equality compares <see cref="ProjectFile"/> by its <see cref="FileKey"/> and <see cref="Tfm"/>
/// with <see cref="StringComparer.OrdinalIgnoreCase"/>, so a project path that reaches the server in
/// another spelling — different casing, separators or <c>.</c>/<c>..</c> segments — still names one
/// owner. The strings are kept as supplied so logs and display names show the original spelling.
/// </remarks>
public readonly record struct ProjectOwner(string ProjectFile, string Tfm)
{
    // Built once here rather than on every Equals/GetHashCode: the key sits in hot dictionaries.
    private readonly FileKey _projectFileKey = FileKey.FromPath(ProjectFile);

    /// <summary>The project file path, as supplied.</summary>
    /// <remarks>Get-only, so a <c>with</c> expression cannot change it out from under the cached key.</remarks>
    public string ProjectFile { get; } = ProjectFile;

    /// <summary>Sentinel used when the owning project is not yet known (e.g. no baseline received).</summary>
    public static readonly ProjectOwner Unknown = new(string.Empty, string.Empty);

    /// <summary>Gets whether the owning project has been identified (a non-empty <see cref="ProjectFile"/>).</summary>
    public bool IsKnown => !string.IsNullOrEmpty(ProjectFile);

    /// <summary>Compares the project files by <see cref="FileKey"/> and the TFMs ordinally, ignoring case.</summary>
    public bool Equals(ProjectOwner other) =>
        _projectFileKey.Equals(other._projectFileKey) &&
        StringComparer.OrdinalIgnoreCase.Equals(Tfm, other.Tfm);

    /// <summary>Hashes both components ordinally, ignoring case, consistent with <see cref="Equals(ProjectOwner)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return _projectFileKey.GetHashCode() * 397
                   ^ StringComparer.OrdinalIgnoreCase.GetHashCode(Tfm ?? string.Empty);
        }
    }
}
