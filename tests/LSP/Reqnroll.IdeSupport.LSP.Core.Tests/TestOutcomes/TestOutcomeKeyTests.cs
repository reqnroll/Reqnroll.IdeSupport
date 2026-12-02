using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.TestOutcomes;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.TestOutcomes;

public class TestOutcomeKeyTests
{
    private const string Type = "Specs.Features.CalculatorFeature";

    [Theory]
    [InlineData(@"c:\repo\bin\specs.DLL")]               // case
    [InlineData("C:/Repo/bin/Specs.dll")]                // forward slashes
    [InlineData(@"C:\Repo\obj\..\bin\Specs.dll")]        // dot segments
    public void A_key_built_directly_matches_one_built_for_lookup(string persistedSpelling)
    {
        // Persistence rebuilds keys with the constructor, from whatever spelling was saved.
        var persisted = new TestOutcomeKey(persistedSpelling, Type, "Add");
        var lookup = TestOutcomeKey.ForLookup(@"C:\Repo\bin\Specs.dll", Type, "Add(System.String)");

        TestOutcomeKey.Comparer.Equals(persisted, lookup).Should().BeTrue();
        TestOutcomeKey.Comparer.GetHashCode(persisted).Should().Be(TestOutcomeKey.Comparer.GetHashCode(lookup));
    }

    [Fact]
    public void Type_and_method_names_stay_case_sensitive()
    {
        var a = TestOutcomeKey.ForLookup(@"C:\Repo\bin\Specs.dll", Type, "Add");

        TestOutcomeKey.Comparer.Equals(a, TestOutcomeKey.ForLookup(@"C:\Repo\bin\Specs.dll", Type, "add"))
            .Should().BeFalse();
        TestOutcomeKey.Comparer.Equals(a, TestOutcomeKey.ForLookup(@"C:\Repo\bin\Specs.dll", Type.ToLowerInvariant(), "Add"))
            .Should().BeFalse();
    }

    [Fact]
    public void Foreign_container_is_not_the_local_one_on_the_current_drive()
    {
        TestOutcomeKey.Comparer.Equals(
                new TestOutcomeKey("/workspaces/sln/bin/Specs.dll", Type, "Add"),
                new TestOutcomeKey(@"C:\workspaces\sln\bin\Specs.dll", Type, "Add"))
            .Should().BeFalse();
    }

    [Fact]
    public void SourceKey_is_the_file_key_of_the_source_and_the_source_keeps_its_spelling()
    {
        var key = new TestOutcomeKey("C:/Repo/bin/Specs.dll", Type, "Add");

        key.Source.Should().Be("C:/Repo/bin/Specs.dll");
        key.SourceKey.Should().Be(FileKey.FromPath(@"c:\repo\bin\specs.dll"));
    }
}
