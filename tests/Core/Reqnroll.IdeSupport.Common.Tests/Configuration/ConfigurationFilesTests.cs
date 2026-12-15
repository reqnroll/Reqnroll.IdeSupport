using AwesomeAssertions;
using Reqnroll.IdeSupport.Common.Configuration.Loading;
using Xunit;

namespace Reqnroll.IdeSupport.Common.Tests.Configuration;

public class ConfigurationFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "rnr-cfgfiles-" + Guid.NewGuid().ToString("N"));

    public ConfigurationFilesTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Every_file_the_provider_can_load_is_watched()
    {
        ConfigurationFiles.WatchedFileNames.Should().BeEquivalentTo(
            "reqnroll.json", "specflow.json", "App.config", "specsync.json", "deveroom.json");
    }

    [Theory]
    [InlineData("reqnroll.json", ConfigurationFileFormat.ReqnrollJson)]
    [InlineData("specflow.json", ConfigurationFileFormat.ReqnrollJson)]
    [InlineData("App.config", ConfigurationFileFormat.SpecFlowXml)]
    [InlineData("specsync.json", ConfigurationFileFormat.SpecSyncJson)]
    [InlineData("deveroom.json", ConfigurationFileFormat.IdeSupportJson)]
    public void Each_file_is_read_with_its_own_format(string fileName, ConfigurationFileFormat format)
    {
        ConfigurationFiles.TryGetDefinition(Path.Combine(_folder, fileName.ToUpperInvariant()), out var definition)
            .Should().BeTrue("file names match case-insensitively");

        definition.Format.Should().Be(format);
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("reqnroll.json.bak")]
    public void Other_files_are_not_configuration_files(string fileName)
    {
        ConfigurationFiles.IsConfigurationFile(Path.Combine(_folder, fileName)).Should().BeFalse();
    }

    [Fact]
    public void The_primary_file_is_the_first_existing_of_reqnroll_json_specflow_json_then_App_config()
    {
        var fileSystem = new FileSystemForIDE();
        File.WriteAllText(Path.Combine(_folder, "App.config"), "<configuration/>");
        ConfigurationFiles.FindPrimaryConfigFile(fileSystem, _folder).Should().EndWith("App.config");

        File.WriteAllText(Path.Combine(_folder, "specflow.json"), "{}");
        ConfigurationFiles.FindPrimaryConfigFile(fileSystem, _folder).Should().EndWith("specflow.json");

        File.WriteAllText(Path.Combine(_folder, "reqnroll.json"), "{}");
        ConfigurationFiles.FindPrimaryConfigFile(fileSystem, _folder).Should().EndWith("reqnroll.json");
    }

    private string MakeFolder(string name)
    {
        var folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string WriteFile(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        File.WriteAllText(path, "{}");
        return path;
    }

    [Fact]
    public void The_project_configuration_file_is_found_beside_the_project()
    {
        var projectFolder = MakeFolder("project");
        var outputAssembly = Path.Combine(MakeFolder("bin"), "My.Tests.dll");
        var projectConfig = WriteFile(projectFolder, "reqnroll.json");

        ConfigurationFiles.FindPrimaryConfigFile(new FileSystemForIDE(), projectFolder, outputAssembly)
            .Should().Be(projectConfig);
    }

    [Fact]
    public void A_configuration_file_beside_the_built_assembly_is_the_fallback()
    {
        var projectFolder = MakeFolder("project");
        var outputFolder = MakeFolder("bin");
        var outputConfig = WriteFile(outputFolder, "reqnroll.json");

        ConfigurationFiles.FindPrimaryConfigFile(new FileSystemForIDE(), projectFolder, Path.Combine(outputFolder, "My.Tests.dll"))
            .Should().Be(outputConfig);
    }

    [Fact]
    public void The_project_folder_wins_over_the_output_folder_even_for_a_lower_priority_file_name()
    {
        var projectFolder = MakeFolder("project");
        var outputFolder = MakeFolder("bin");
        var projectConfig = WriteFile(projectFolder, "App.config");
        WriteFile(outputFolder, "reqnroll.json");

        ConfigurationFiles.FindPrimaryConfigFile(new FileSystemForIDE(), projectFolder, Path.Combine(outputFolder, "My.Tests.dll"))
            .Should().Be(projectConfig);
    }

    [Fact]
    public void No_configuration_file_in_either_folder_gives_null()
    {
        var projectFolder = MakeFolder("project");
        var outputAssembly = Path.Combine(MakeFolder("bin"), "My.Tests.dll");

        ConfigurationFiles.FindPrimaryConfigFile(new FileSystemForIDE(), projectFolder, outputAssembly)
            .Should().BeNull();
    }

    [Fact]
    public void A_null_output_assembly_path_leaves_only_the_project_folder_to_search()
        => AssertOnlyTheProjectFolderIsSearched(null);

    [Fact]
    public void An_empty_output_assembly_path_leaves_only_the_project_folder_to_search()
        => AssertOnlyTheProjectFolderIsSearched("");

    private void AssertOnlyTheProjectFolderIsSearched(string? outputAssemblyPath)
    {
        var projectFolder = MakeFolder("project");
        var fileSystem = new FileSystemForIDE();

        ConfigurationFiles.FindPrimaryConfigFile(fileSystem, projectFolder, outputAssemblyPath).Should().BeNull();

        var projectConfig = WriteFile(projectFolder, "reqnroll.json");
        ConfigurationFiles.FindPrimaryConfigFile(fileSystem, projectFolder, outputAssemblyPath).Should().Be(projectConfig);
    }

    [Fact]
    public void A_missing_project_folder_leaves_only_the_output_folder_to_search()
    {
        var outputFolder = MakeFolder("bin");
        var outputConfig = WriteFile(outputFolder, "reqnroll.json");

        ConfigurationFiles.FindPrimaryConfigFile(new FileSystemForIDE(), null, Path.Combine(outputFolder, "My.Tests.dll"))
            .Should().Be(outputConfig);
    }
}
