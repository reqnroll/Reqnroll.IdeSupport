using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Workspace;

public class ProjectKeyTests
{
    [Theory]
    [InlineData(@"c:\proj\a.csproj")]              // case
    [InlineData("C:/Proj/A.csproj")]               // forward slashes
    [InlineData(@"C:\Proj\Sub\..\A.csproj")]       // dot segments
    public void Spellings_of_one_project_file_are_one_key(string spelling)
    {
        var a = new ProjectKey(@"C:\Proj\A.csproj", ".NETCoreApp,Version=v8.0");
        var b = new ProjectKey(spelling, ".netcoreapp,version=V8.0");

        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
        new HashSet<ProjectKey> { a, b }.Should().ContainSingle();
    }

    [Fact]
    public void ProjectFileKey_is_the_file_key_of_the_supplied_path_which_is_kept()
    {
        var key = new ProjectKey("C:/Proj/A.csproj", "net8.0");

        key.ProjectFile.Should().Be("C:/Proj/A.csproj");
        key.ProjectFileKey.Should().Be(FileKey.FromPath(@"c:\proj\a.csproj"));
    }

    [Fact]
    public void Foreign_project_path_is_not_the_local_one_on_the_current_drive()
    {
        new ProjectKey("/workspaces/sln/A.csproj", "net8.0")
            .Should().NotBe(new ProjectKey(@"C:\workspaces\sln\A.csproj", "net8.0"));
    }
}
