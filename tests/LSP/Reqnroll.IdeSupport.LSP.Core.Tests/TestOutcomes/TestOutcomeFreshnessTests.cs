using Reqnroll.IdeSupport.Common.TestOutcomes;
using Reqnroll.IdeSupport.LSP.Core.TestOutcomes;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.TestOutcomes;

/// <summary>
/// <see cref="TestOutcomeFreshness"/> is the single source of truth for "is this outcome still
/// describing the code that produced it" — used directly here, and cross-checked against
/// Reqnroll.IdeSupport.LSP.Server's <c>GetTestOutcomeHandler.IsStale</c> (a different assembly, so
/// that consistency check lives in that project's own test suite instead of here — see
/// TestOutcomeFreshnessConsistencyTests in Reqnroll.IdeSupport.LSP.Server.Tests).
/// </summary>
public class TestOutcomeFreshnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reqnroll-freshness-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string NewContainer()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "Specs.dll");
        File.WriteAllText(path, "not a real assembly, just needs a write time");
        return path;
    }

    [Fact]
    public void IsFresh_is_true_only_when_the_source_was_written_at_or_before_lastUpdated()
    {
        var container = NewContainer();
        var writtenUtc = File.GetLastWriteTimeUtc(container);

        TestOutcomeFreshness.IsFresh(container, writtenUtc, TestOutcomeFreshness.DefaultSourceLastWriteUtc).Should().BeTrue("recorded at the same instant the container was last written");
        TestOutcomeFreshness.IsFresh(container, writtenUtc.AddSeconds(1), TestOutcomeFreshness.DefaultSourceLastWriteUtc).Should().BeTrue("recorded after the write — still describes current code");
        TestOutcomeFreshness.IsFresh(container, writtenUtc.AddSeconds(-1), TestOutcomeFreshness.DefaultSourceLastWriteUtc).Should().BeFalse("recorded before the write — the container was rebuilt since");
    }

    [Fact]
    public void IsFresh_treats_an_unresolvable_write_time_as_not_fresh()
    {
        // Missing file, and any other "can't tell" signal from the lookup func (an IO exception,
        // a permission failure) - both come back as null from the func, and both must mean "not fresh",
        // never "fresh by default".
        TestOutcomeFreshness.IsFresh(@"C:\does\not\exist.dll", DateTime.UtcNow, TestOutcomeFreshness.DefaultSourceLastWriteUtc).Should().BeFalse();
        TestOutcomeFreshness.IsFresh("whatever.dll", DateTime.UtcNow, _ => null).Should().BeFalse("a lookup func returning null for any reason means untrustworthy, not fresh");
    }

    [Fact]
    public void DefaultSourceLastWriteUtc_never_throws_for_a_missing_file()
        => TestOutcomeFreshness.DefaultSourceLastWriteUtc(@"C:\does\not\exist.dll").Should().BeNull();

    private static readonly DateTime Built = new(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc);

    private static MethodOutcome Outline(params (string Display, TestOutcomeKind Kind, DateTime Recorded)[] rows)
    {
        var key = TestOutcomeKey.From(@"C:\repo\Specs.dll", "Ns.Feature", "Outline()", "Ns.Feature.Outline")!;
        var rowOutcomes = rows.Select(r => new RowOutcome(r.Display, r.Kind, 1, null, null, null, false, "run", r.Recorded, Array.Empty<StepTraceEntry>())).ToList();
        return new MethodOutcome(key, TestOutcomeStore.Aggregate(rowOutcomes), rowOutcomes, rows.Max(r => r.Recorded));
    }

    [Fact]
    public void WithoutStaleRows_drops_a_row_recorded_before_the_last_build_and_recomputes_the_aggregate()
    {
        // The old row's display name carries example values that were edited since; it failed back then.
        var outcome = Outline(
            ("Outline(1,a,1.50)", TestOutcomeKind.Passed, Built.AddMinutes(5)),
            ("Outline(2,a,3)", TestOutcomeKind.Failed, Built.AddHours(-18)),
            ("Outline(2,a,3.5)", TestOutcomeKind.Passed, Built.AddMinutes(5)));

        var result = TestOutcomeFreshness.WithoutStaleRows(outcome, _ => Built);

        result.Rows.Select(r => r.DisplayName).Should().Equal("Outline(1,a,1.50)", "Outline(2,a,3.5)");
        result.Aggregate.Should().Be(TestOutcomeKind.Passed, "the failure belonged to an example that no longer exists");
        result.LastUpdatedUtc.Should().Be(outcome.LastUpdatedUtc);
    }

    [Fact]
    public void WithoutStaleRows_keeps_rows_recorded_at_or_after_the_last_build()
    {
        var outcome = Outline(
            ("Outline(1)", TestOutcomeKind.Passed, Built),
            ("Outline(2)", TestOutcomeKind.Failed, Built.AddMinutes(1)));

        TestOutcomeFreshness.WithoutStaleRows(outcome, _ => Built).Should().BeSameAs(outcome);
    }

    [Fact]
    public void WithoutStaleRows_leaves_a_wholly_stale_or_undeterminable_outcome_to_IsFresh()
    {
        var outcome = Outline(("Outline(1)", TestOutcomeKind.Passed, Built.AddMinutes(-1)));

        TestOutcomeFreshness.WithoutStaleRows(outcome, _ => Built).Should().BeSameAs(outcome, "with no fresh row the method itself is stale, which IsFresh reports");
        TestOutcomeFreshness.WithoutStaleRows(outcome, _ => null).Should().BeSameAs(outcome);
    }
}
