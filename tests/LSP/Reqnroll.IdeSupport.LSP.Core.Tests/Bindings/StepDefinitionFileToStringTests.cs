namespace Reqnroll.IdeSupport.LSP.Core.Tests.Bindings;

/// <summary>
/// Records derived from <see cref="FileDetails"/> must print only the file path: their
/// <see cref="StepDefinitionFile.Content"/> is a whole syntax tree, whose <c>ToString</c> is the
/// complete source text.
/// </summary>
public class StepDefinitionFileToStringTests
{
    private const string Source = "public class Steps { public void MarkerMethodName() { } }";

    [Fact]
    public void CSharpStepDefinitionFile_prints_only_its_path()
    {
        var details = FileDetails.FromPath(Path.Combine(Path.GetTempPath(), "Steps.cs"));

        var file = details.WithCSharpContent(Source);

        file.ToString().Should().Be(details.FullName);
        $"{file}".Should().NotContain("MarkerMethodName");
    }

    [Fact]
    public void StepDefinitionFile_prints_only_its_path()
    {
        var details = FileDetails.FromPath(Path.Combine(Path.GetTempPath(), "Steps.cs"));

        var file = new StepDefinitionFile(details, CSharpSyntaxTree.ParseText(Source));

        file.ToString().Should().Be(details.FullName);
    }
}
