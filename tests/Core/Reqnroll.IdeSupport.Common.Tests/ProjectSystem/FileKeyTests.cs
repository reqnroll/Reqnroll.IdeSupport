using Reqnroll.IdeSupport.Common.ProjectSystem;

namespace Reqnroll.IdeSupport.Common.Tests.ProjectSystem;

public class FileKeyTests
{
    // ── Spellings of one local file share a key ─────────────────────────────────────────────

    [Theory]
    [InlineData(@"C:\Repo\Specs\Steps.cs", @"c:\repo\specs\steps.cs")]          // case
    [InlineData(@"C:\Repo\Specs\Steps.cs", "C:/Repo/Specs/Steps.cs")]            // forward slashes
    [InlineData(@"C:\Repo\Specs\Steps.cs", @"C:\Repo/Specs\Steps.cs")]           // mixed separators
    [InlineData(@"C:\Repo\Specs\Steps.cs", @"C:\Repo\Other\..\Specs\.\Steps.cs")] // dot segments
    public void Spellings_of_one_path_are_equal(string a, string b)
    {
        var keyA = FileKey.FromPath(a);
        var keyB = FileKey.FromPath(b);

        keyA.Should().Be(keyB);
        keyA.GetHashCode().Should().Be(keyB.GetHashCode());
    }

    [Theory]
    [InlineData("file:///C:/Repo/Specs/a.feature")]
    [InlineData("file:///c:/Repo/Specs/a.feature")]
    [InlineData("file:///c%3A/Repo/Specs/a.feature")]   // VS Code percent-encodes the drive colon
    [InlineData("file:///c%3a/repo/specs/a.feature")]
    [InlineData("FILE:///C:/Repo/Specs/a.feature")]
    [InlineData("file://localhost/C:/Repo/Specs/a.feature")]
    [InlineData("file://C:/Repo/Specs/a.feature")]         // malformed: drive letter in the host slot
    [InlineData("file://c%3A/Repo/Specs/a.feature")]
    public void File_uri_spellings_equal_the_path_key(string uri)
    {
        var fromUri = FileKey.FromUri(uri);
        var fromPath = FileKey.FromPath(@"C:\Repo\Specs\a.feature");

        fromUri.Should().Be(fromPath);
        fromUri.GetHashCode().Should().Be(fromPath.GetHashCode());
        fromUri.IsFilePath.Should().BeTrue();
    }

    [Fact]
    public void Percent_encoded_characters_in_the_path_are_decoded()
    {
        FileKey.FromUri("file:///C:/My%20Repo/a%23b.feature")
            .Should().Be(FileKey.FromPath(@"C:\My Repo\a#b.feature"));
    }

    [Fact]
    public void Unc_file_uri_equals_the_unc_path()
    {
        FileKey.FromUri("file://server/share/Specs/a.feature")
            .Should().Be(FileKey.FromPath(@"\\server\share\Specs\a.feature"));
    }

    [Fact]
    public void Text_without_a_scheme_is_keyed_as_a_path()
    {
        FileKey.FromUri(@"C:\Repo\a.feature").Should().Be(FileKey.FromPath("C:/Repo/a.feature"));
    }

    [Fact]
    public void Value_keeps_the_casing_of_the_spelling_it_was_built_from()
    {
        FileKey.FromPath("C:/Repo/Specs/Steps.cs").Value.Should().Be(@"C:\Repo\Specs\Steps.cs");
    }

    // ── Distinct files stay distinct ────────────────────────────────────────────────────────

    [Fact]
    public void Different_files_are_not_equal()
    {
        FileKey.FromPath(@"C:\Repo\a.cs").Should().NotBe(FileKey.FromPath(@"C:\Repo\b.cs"));
    }

    [Theory]
    [InlineData("/workspaces/host-solution/Steps.cs")]  // devcontainer build
    [InlineData("/_/Steps.cs")]                         // deterministic / CI build
    public void Foreign_pdb_path_is_not_rebased_onto_the_local_drive(string foreignPath)
    {
        var key = FileKey.FromPath(foreignPath);
        var rebased = FileKey.FromPath(@"C:" + foreignPath.Replace('/', '\\'));

        key.Value.Should().NotContain(":");
        key.Should().NotBe(rebased);
        key.Should().Be(FileKey.FromPath(foreignPath));
    }

    [Fact]
    public void Non_file_uri_is_keyed_on_its_text_and_never_equals_a_path()
    {
        var untitled = FileKey.FromUri("untitled:Untitled-1");

        untitled.IsFilePath.Should().BeFalse();
        untitled.Value.Should().Be("untitled:Untitled-1");
        untitled.Should().Be(FileKey.FromUri("UNTITLED:Untitled-1"));
        untitled.Should().NotBe(FileKey.FromPath("untitled:Untitled-1"));
    }

    [Fact]
    public void Git_uri_of_a_file_is_not_the_file()
    {
        FileKey.FromUri("git:/C:/Repo/a.feature?ref=HEAD")
            .Should().NotBe(FileKey.FromUri("file:///C:/Repo/a.feature"));
    }

    // ── Empty ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Absent_path_or_uri_is_empty(string? text)
    {
        FileKey.FromPath(text).IsEmpty.Should().BeTrue();
        FileKey.FromUri(text).IsEmpty.Should().BeTrue();
        FileKey.FromPath(text).Should().Be(FileKey.Empty);
        FileKey.FromPath(text).IsFilePath.Should().BeFalse();
    }

    [Fact]
    public void Empty_is_equal_to_itself_but_is_the_same_file_as_nothing()
    {
        // Equals stays reflexive so the key can live in a dictionary; IsSameFile follows
        // PathUtils.IsSamePath, where "no file" matches nothing.
        FileKey.Empty.Equals(FileKey.Empty).Should().BeTrue();
        FileKey.Empty.IsSameFile(FileKey.Empty).Should().BeFalse();
        FileKey.FromPath(@"C:\a.cs").IsSameFile(FileKey.FromPath("c:/A.cs")).Should().BeTrue();
    }

    [Fact]
    public void Agrees_with_PathUtils_IsSamePath()
    {
        const string a = @"C:\Repo\Specs\Steps.cs";
        const string b = "c:/repo/specs/../specs/steps.cs";

        PathUtils.IsSamePath(a, b).Should().BeTrue();
        FileKey.FromPath(a).IsSameFile(FileKey.FromPath(b)).Should().BeTrue();
    }
}
