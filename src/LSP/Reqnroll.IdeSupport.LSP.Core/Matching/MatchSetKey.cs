#nullable enable

using System;
using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.LSP.Core.Matching;

/// <summary>
/// The composite cache key for <see cref="IBindingMatchService"/>: a feature document URI plus
/// the project whose registry was used to compute the match set.
/// A shared/linked feature may have one match set per owning project.
/// </summary>
/// <remarks>
/// Equality compares <see cref="DocumentId"/> by its <see cref="FileKey"/> and <see cref="Owner"/>
/// by its own equality, so stores, lookups and the per-document and per-project invalidation sweeps
/// all treat every spelling of the same document URI or project as one key.
/// </remarks>
public readonly record struct MatchSetKey(string DocumentId, ProjectOwner Owner)
{
    // Built once here rather than on every Equals/GetHashCode: the key sits in hot dictionaries.
    private readonly FileKey _documentKey = FileKey.FromUri(DocumentId);

    /// <summary>The feature document URI, as supplied.</summary>
    /// <remarks>Get-only, so a <c>with</c> expression cannot change it out from under the cached key.</remarks>
    public string DocumentId { get; } = DocumentId;

    /// <summary>The document's <see cref="FileKey"/>, for sweeps that compare documents across keys.</summary>
    public FileKey DocumentKey => _documentKey;

    /// <summary>Builds a key with <see cref="ProjectOwner.Unknown"/> for the pre-baseline case.</summary>
    public static MatchSetKey ForUnknownProject(string documentId) =>
        new(documentId, ProjectOwner.Unknown);

    /// <summary>Compares <see cref="DocumentId"/> by <see cref="FileKey"/>, and <see cref="Owner"/> by its own equality.</summary>
    public bool Equals(MatchSetKey other) =>
        _documentKey.Equals(other._documentKey) &&
        Owner.Equals(other.Owner);

    /// <summary>Hashes consistently with <see cref="Equals(MatchSetKey)"/>.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            return _documentKey.GetHashCode() * 397
                   ^ Owner.GetHashCode();
        }
    }
}
