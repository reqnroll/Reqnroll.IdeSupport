#nullable enable

using System;
using System.IO;
using System.Linq;

namespace Reqnroll.IdeSupport.LSP.Core.TestOutcomes;

/// <summary>
/// Single source of truth for "is this outcome still describing the code that produced it": the
/// container assembly must exist and not have been written to (rebuilt) since the outcome's
/// <c>LastUpdatedUtc</c>. Used by both <see cref="TestOutcomePersistence"/> (load-time pruning) and
/// <c>GetTestOutcomeHandler</c> (per-lookup staleness, in Reqnroll.IdeSupport.LSP.Server), which used
/// to be two independently written copies of this rule that disagreed on the "can't determine the
/// container's write time" path. <c>public</c> (not <c>internal</c>) because that consumer lives in a
/// different assembly.
/// </summary>
public static class TestOutcomeFreshness
{
    public static bool IsFresh(string source, DateTime lastUpdatedUtc, Func<string, DateTime?> sourceLastWriteUtc)
    {
        var written = sourceLastWriteUtc(source);
        return written is not null && written.Value <= lastUpdatedUtc;
    }

    /// <summary>
    /// Drops the rows recorded before the container was last written. A method's
    /// <c>LastUpdatedUtc</c> follows its newest row, so a method can be fresh while some of its rows
    /// are not: a Scenario Outline whose Examples cell was edited and re-run keeps the old row under
    /// its old display name (the name carries the example values), and that row describes an example
    /// that no longer exists. Rows recorded after the last build are kept, so running one example
    /// still leaves the other examples' results in place while the container is unchanged.
    /// </summary>
    /// <returns>
    /// <paramref name="outcome"/> itself when every row is fresh, or when the write time can't be
    /// determined or no row is fresh (the method as a whole is then stale, which
    /// <see cref="IsFresh"/> reports); otherwise a copy holding only the fresh rows, with the
    /// aggregate recomputed over them.
    /// </returns>
    public static MethodOutcome WithoutStaleRows(MethodOutcome outcome, Func<string, DateTime?> sourceLastWriteUtc)
    {
        var written = sourceLastWriteUtc(outcome.Key.Source);
        if (written is null) return outcome;

        var fresh = outcome.Rows.Where(r => written.Value <= r.RecordedUtc).ToList();
        if (fresh.Count == outcome.Rows.Count || fresh.Count == 0) return outcome;

        return outcome with { Rows = fresh, Aggregate = TestOutcomeStore.Aggregate(fresh) };
    }

    public static DateTime? DefaultSourceLastWriteUtc(string source)
    {
        try { return File.Exists(source) ? File.GetLastWriteTimeUtc(source) : null; }
        catch (Exception) { return null; }
    }
}
