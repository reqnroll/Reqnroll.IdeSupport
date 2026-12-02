using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Matching;

public class MatchSetKeyTests
{
    [Fact]
    public void ProjectOwner_equality_ignores_case_in_path_and_tfm()
    {
        var a = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");
        var b = new ProjectOwner(@"c:\PROJ\a.CSPROJ", "NET8.0");

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        a.ProjectFile.Should().Be(@"C:\Proj\A.csproj", "the supplied casing is kept for display");
    }

    [Fact]
    public void ProjectOwner_still_distinguishes_different_projects_and_tfms()
    {
        var a = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");

        a.Should().NotBe(new ProjectOwner(@"C:\Proj\B.csproj", "net8.0"));
        a.Should().NotBe(new ProjectOwner(@"C:\Proj\A.csproj", "net9.0"));
    }

    [Fact]
    public void MatchSetKey_equality_ignores_case_in_document_and_owner()
    {
        var a = new MatchSetKey("file:///c:/proj/f.feature", new ProjectOwner(@"C:\Proj\A.csproj", "net8.0"));
        var b = new MatchSetKey("FILE:///C:/PROJ/F.FEATURE", new ProjectOwner(@"c:\proj\a.csproj", "NET8.0"));

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        new HashSet<MatchSetKey> { a, b }.Should().ContainSingle();
    }

    [Fact]
    public void MatchSetKey_still_distinguishes_different_documents_and_owners()
    {
        var owner = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");
        var a = new MatchSetKey("file:///c:/proj/f.feature", owner);

        a.Should().NotBe(new MatchSetKey("file:///c:/proj/g.feature", owner));
        a.Should().NotBe(MatchSetKey.ForUnknownProject("file:///c:/proj/f.feature"));
    }

    [Theory]
    [InlineData("file:///c%3A/proj/f.feature")]           // VS Code percent-encodes the drive colon
    [InlineData("file:///C:/proj/sub/../f.feature")]      // dot segments
    [InlineData(@"C:\proj\f.feature")]                    // a bare path
    public void MatchSetKey_spellings_of_one_document_are_one_key(string spelling)
    {
        var owner = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");
        var a = new MatchSetKey("file:///c:/proj/f.feature", owner);
        var b = new MatchSetKey(spelling, owner);

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        b.DocumentId.Should().Be(spelling, "the supplied spelling is kept");
    }

    [Fact]
    public void MatchSetKey_untitled_document_is_not_a_file()
    {
        var owner = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");

        new MatchSetKey("untitled:Untitled-1", owner)
            .Should().NotBe(new MatchSetKey("file:///c:/Untitled-1", owner));
        new MatchSetKey("untitled:Untitled-1", owner)
            .Should().Be(new MatchSetKey("untitled:Untitled-1", owner));
    }

    [Fact]
    public void Default_keys_hash_and_compare_without_throwing()
    {
        var act = () => (default(ProjectOwner).GetHashCode(), default(MatchSetKey).GetHashCode(), default(ProjectKey).GetHashCode());

        act.Should().NotThrow();
        default(ProjectOwner).Should().Be(default(ProjectOwner));
        default(MatchSetKey).Should().Be(default(MatchSetKey));
        default(ProjectKey).Should().Be(default(ProjectKey));
    }

    [Fact]
    public void ProjectKey_equality_ignores_case_in_path_and_tfm()
    {
        var a = new ProjectKey(@"C:\Proj\A.csproj", ".NETCoreApp,Version=v8.0");
        var b = new ProjectKey(@"c:\PROJ\a.CSPROJ", ".netcoreapp,version=V8.0");

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        a.Should().NotBe(new ProjectKey(@"C:\Proj\B.csproj", ".NETCoreApp,Version=v8.0"));
    }
}
