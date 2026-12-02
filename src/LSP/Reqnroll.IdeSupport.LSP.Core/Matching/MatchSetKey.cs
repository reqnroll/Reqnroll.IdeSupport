#nullable enable

using System;

namespace Reqnroll.IdeSupport.LSP.Core.Matching;

/// <summary>
/// The composite cache key for <see cref="IBindingMatchService"/>: a feature document URI plus
/// the project whose registry was used to compute the match set.
/// A shared/linked feature may have one match set per owning project.
/// </summary>
/// <remarks>
/// Equality compares <see cref="DocumentId"/> with <see cref="StringComparer.OrdinalIgnoreCase"/>
/// and <see cref="Owner"/> by its own case-insensitive equality, so stores, lookups and the
/// per-document and per-project invalidation sweeps all treat differently-cased spellings of the
/// same URI or project as one key.
/// </remarks>
public readonly record struct MatchSetKey(string DocumentId, ProjectOwner Owner)
{
    /// <summary>Builds a key with <see cref="ProjectOwner.Unknown"/> for the pre-baseline case.</summary>
    public static MatchSetKey ForUnknownProject(string documentId) =>
        new(documentId, ProjectOwner.Unknown);

    /// <summary>Compares <see cref="DocumentId"/> ordinally ignoring case, and <see cref="Owner"/> by its own equality.</summary>
    public bool Equals(MatchSetKey other) =>
        StringComparer.OrdinalIgnoreCase.Equals(DocumentId, other.DocumentId) &&
        Owner.Equals(other.Owner);

    /// <summary>Hashes consistently with <see cref="Equals(MatchSetKey)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return StringComparer.OrdinalIgnoreCase.GetHashCode(DocumentId ?? string.Empty) * 397
                   ^ Owner.GetHashCode();
        }
    }
}
