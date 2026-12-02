using Reqnroll.IdeSupport.VisualStudio.Wizards.Utilities;

namespace Reqnroll.IdeSupport.VisualStudio.Wizards.Tests.Utilities;

public class ChangeLogSelectorTests
{
    // The shape tools/Changelog.ps1 Export writes for the Visual Studio package.
    private const string ReleasedNotes = """
        # Changelog for Visual Studio

        ## [2026.3] - 2026-11-30

        ### Added

        - Notes of 2026.3.

        ## [2026.2] - 2026-10-25

        ### Fixed

        - Notes of 2026.2.

        ## [2026.1] - 2026-10-21

        Initial release.

        [2026.3]: https://example.test/compare/v2026.2.1564...v2026.3.1700
        [2026.2]: https://example.test/compare/v2026.1.1494...v2026.2.1564
        [2026.1]: https://example.test/releases/tag/v2026.1.1494
        """;

    private const string UnreleasedNotes = """
        # Changelog for Visual Studio

        ## [Unreleased]

        ### Added

        - Notes not released yet.

        ## [2026.2] - 2026-10-25

        ### Fixed

        - Notes of 2026.2.

        [Unreleased]: https://example.test/compare/v2026.2.1564...HEAD
        [2026.2]: https://example.test/compare/v2026.1.1494...v2026.2.1564
        """;

    [Fact]
    public void Selects_the_new_version_and_ignores_build_numbers()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.3.1700", "2026.2.1564");

        result.Should().StartWith("## 2026.3 - 2026-11-30").And.Contain("Notes of 2026.3.");
        result.Should().NotContain("Notes of 2026.2.").And.NotContain("Initial release.");
    }

    [Fact]
    public void Selects_every_version_since_the_old_one_newest_first()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.3.1700", "2026.1.1494");

        result.Should().Contain("Notes of 2026.3.").And.Contain("Notes of 2026.2.").And.NotContain("Initial release.");
        result.IndexOf("Notes of 2026.3.", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("Notes of 2026.2.", StringComparison.Ordinal));
    }

    [Fact]
    public void Leaves_out_versions_newer_than_the_new_one()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.2.1564", "2026.1.1494");

        result.Should().StartWith("## 2026.2 - 2026-10-25").And.NotContain("Notes of 2026.3.");
    }

    [Fact]
    public void Selects_every_version_up_to_the_new_one_when_the_old_one_is_unknown()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.2.1564", null);

        result.Should().Contain("Notes of 2026.2.").And.Contain("Initial release.").And.NotContain("Notes of 2026.3.");
    }

    [Fact]
    public void Shows_the_new_version_after_an_update_that_only_changed_the_build_number()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.3.1710", "2026.3.1700");

        result.Should().StartWith("## 2026.3 - 2026-11-30").And.NotContain("Notes of 2026.2.");
    }

    [Fact]
    public void Treats_unreleased_as_the_new_version_when_it_has_no_heading()
    {
        var result = ChangeLogSelector.Select(UnreleasedNotes, "2026.3.99999", "2026.2.1564");

        result.Should().StartWith("## Unreleased").And.Contain("Notes not released yet.").And.NotContain("Notes of 2026.2.");
    }

    [Fact]
    public void Ignores_unreleased_when_the_new_version_has_a_heading()
    {
        var notes = ReleasedNotes.Replace("## [2026.3]", "## [Unreleased]\n\n- Not yet.\n\n## [2026.3]");

        var result = ChangeLogSelector.Select(notes, "2026.3.1700", "2026.2.1564");

        result.Should().StartWith("## 2026.3").And.NotContain("Not yet.");
    }

    [Fact]
    public void Removes_the_title_and_the_link_definitions()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "2026.3.1700", "2026.1.1494");

        result.Should().NotContain("# Changelog for Visual Studio").And.NotContain("https://example.test");
        result.Should().NotContain("[2026.");
    }

    [Fact]
    public void Returns_every_version_when_the_new_version_cannot_be_read()
    {
        var result = ChangeLogSelector.Select(ReleasedNotes, "local", "2026.2.1564");

        result.Should().Contain("Notes of 2026.3.").And.Contain("Initial release.");
    }

    [Fact]
    public void Returns_empty_when_nothing_matches()
    {
        ChangeLogSelector.Select(ReleasedNotes, "2025.1.1", null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Some text without version headings.")]
    public void Returns_empty_for_notes_without_versions(string notes)
    {
        ChangeLogSelector.Select(notes, "2026.3.1700", "2026.2.1564").Should().BeEmpty();
    }
}
