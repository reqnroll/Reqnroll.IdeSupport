using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Reqnroll.IdeSupport.LSP.Core.Workspace;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.LspNotifications;

/// <summary>
/// <see cref="VsProjectPayloadBuilder.BuildProjectLoadedParamsJsonAsync"/> reads DTE on the UI
/// thread and queries NuGet, so it is not practical to unit test directly. The JSON it sends is
/// produced by <see cref="VsProjectPayloadBuilder.SerializeProjectLoadedParams"/>, which is pure and
/// covered here, including how the server reads the result back.
/// </summary>
public class VsProjectPayloadBuilderTests
{
    private const string ProjectFile = @"C:\repos\Shop\tests\Shop.Specs\Shop.Specs.csproj";

    private static string Serialize(string? defaultNamespace) =>
        VsProjectPayloadBuilder.SerializeProjectLoadedParams(
            workspaceFolder: @"C:\repos\Shop",
            projectFile: ProjectFile,
            projectFolder: @"C:\repos\Shop\tests\Shop.Specs",
            outputAssemblyPath: @"C:\repos\Shop\tests\Shop.Specs\bin\Debug\net8.0\Shop.Specs.dll",
            targetFrameworkMoniker: ".NETCoreApp,Version=v8.0",
            defaultNamespace: defaultNamespace,
            packageReferences: new object[]
            {
                new { packageId = "Reqnroll", version = "3.3.4", installPath = @"C:\nuget\reqnroll\3.3.4" }
            });

    private static LspReqnrollProject ReadAsServer(string json) =>
        new(JsonConvert.DeserializeObject<ReqnrollProjectLoadedParams>(json)!, Substitute.For<IIdeScope>());

    [Fact]
    public void Default_namespace_is_sent_as_defaultNamespace()
    {
        var json = JObject.Parse(Serialize("Contoso.Shop.Specifications"));

        json["defaultNamespace"]!.Value<string>().Should().Be("Contoso.Shop.Specifications");
    }

    [Fact]
    public void Server_uses_the_sent_default_namespace_instead_of_the_project_name()
    {
        var project = ReadAsServer(Serialize("Contoso.Shop.Specifications"));

        project.ProjectName.Should().Be("Shop.Specs");
        project.DefaultNamespace.Should().Be("Contoso.Shop.Specifications");
    }

    [Fact]
    public void Surrounding_whitespace_is_trimmed_from_the_default_namespace()
    {
        var json = JObject.Parse(Serialize("  Contoso.Shop.Specifications "));

        json["defaultNamespace"]!.Value<string>().Should().Be("Contoso.Shop.Specifications");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Unavailable_default_namespace_is_omitted(string? defaultNamespace)
    {
        var json = JObject.Parse(Serialize(defaultNamespace));

        json.ContainsKey("defaultNamespace").Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Server_falls_back_to_the_project_name_when_no_default_namespace_is_sent(string? defaultNamespace)
    {
        var project = ReadAsServer(Serialize(defaultNamespace));

        project.DefaultNamespace.Should().Be("Shop.Specs");
    }

    [Fact]
    public void Other_project_loaded_fields_are_still_sent()
    {
        var info = JsonConvert.DeserializeObject<ReqnrollProjectLoadedParams>(Serialize("Contoso.Shop.Specifications"))!;

        info.WorkspaceFolder.Should().Be(@"C:\repos\Shop");
        info.ProjectFile.Should().Be(ProjectFile);
        info.ProjectFolder.Should().Be(@"C:\repos\Shop\tests\Shop.Specs");
        info.OutputAssemblyPath.Should().Be(@"C:\repos\Shop\tests\Shop.Specs\bin\Debug\net8.0\Shop.Specs.dll");
        info.TargetFrameworkMoniker.Should().Be(".NETCoreApp,Version=v8.0");
        info.PackageReferences.Should().ContainSingle();
        info.PackageReferences[0].PackageId.Should().Be("Reqnroll");
        info.PackageReferences[0].Version.Should().Be("3.3.4");
        info.PackageReferences[0].InstallPath.Should().Be(@"C:\nuget\reqnroll\3.3.4");
    }
}
