using Reqnroll.IdeSupport.LSP.Core.Matching;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Matching;

public class ProjectOwnerTests
{
    [Theory]
    [InlineData(@"c:\proj\a.csproj")]              // case
    [InlineData("C:/Proj/A.csproj")]               // forward slashes
    [InlineData(@"C:\Proj\Sub\..\A.csproj")]       // dot segments
    public void Spellings_of_one_project_file_name_one_owner(string spelling)
    {
        var a = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");
        var b = new ProjectOwner(spelling, "NET8.0");

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        new HashSet<ProjectOwner> { a, b }.Should().ContainSingle();
    }

    [Fact]
    public void Supplied_spelling_is_kept_for_display()
    {
        new ProjectOwner("C:/Proj/Sub/../A.csproj", "net8.0").ProjectFile
            .Should().Be("C:/Proj/Sub/../A.csproj");
    }

    [Fact]
    public void Foreign_project_path_is_not_the_local_one_on_the_current_drive()
    {
        new ProjectOwner("/workspaces/sln/A.csproj", "net8.0")
            .Should().NotBe(new ProjectOwner(@"C:\workspaces\sln\A.csproj", "net8.0"));
    }

    [Fact]
    public void With_on_tfm_keeps_the_project_identity()
    {
        var owner = new ProjectOwner(@"C:\Proj\A.csproj", "net8.0");

        (owner with { Tfm = "net9.0" }).Should().Be(new ProjectOwner("c:/proj/a.csproj", "net9.0"));
    }

    [Fact]
    public void Unknown_is_not_known_and_equals_only_itself()
    {
        ProjectOwner.Unknown.IsKnown.Should().BeFalse();
        ProjectOwner.Unknown.Should().Be(new ProjectOwner(string.Empty, string.Empty));
        ProjectOwner.Unknown.Should().NotBe(new ProjectOwner(@"C:\Proj\A.csproj", string.Empty));
    }
}
