using System.IO;
using System.Text.Json;
using System.Xml;
using ReqnrollConnector.Discovery;
using ReqnrollConnector.Utils;

namespace Reqnroll.IdeSupport.LSP.Connector.Tests.Discovery;

/// <summary>
/// Covers <see cref="LegacyAppConfigLoader"/>, which reads the <c>specFlow</c> section of the user's
/// <c>App.config</c>: the values it extracts, and that the file can never make the connector resolve an
/// external entity.
/// </summary>
public sealed class LegacyAppConfigLoaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reqnroll-appconfig-tests", Guid.NewGuid().ToString("N"));

    public LegacyAppConfigLoaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
    }

    private FileDetails Write(string fileName, string content)
    {
        var path = Path.Combine(_directory, fileName);
        File.WriteAllText(path, content);
        return FileDetails.FromPath(path);
    }

    [Fact]
    public void Reads_the_language_binding_culture_and_step_assemblies()
    {
        var config = Write("App.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <specFlow>
                <language feature="de-DE" />
                <bindingCulture name="en-US" />
                <stepAssemblies>
                  <stepAssembly assembly="Shared.Steps" />
                  <stepAssembly assembly="More.Steps" />
                </stepAssemblies>
              </specFlow>
            </configuration>
            """);

        var json = JsonDocument.Parse(LegacyAppConfigLoader.LoadConfiguration(config)!).RootElement;

        json.GetProperty("feature").GetProperty("featureLanguage").GetString().Should().Be("de-DE");
        json.GetProperty("bindingCulture").GetProperty("name").GetString().Should().Be("en-US");
        json.GetProperty("stepAssemblies").EnumerateArray().Select(a => a.GetProperty("assembly").GetString())
            .Should().Equal("Shared.Steps", "More.Steps");
    }

    [Fact]
    public void Returns_null_without_a_specFlow_section()
    {
        var config = Write("App.config", "<configuration><appSettings /></configuration>");

        LegacyAppConfigLoader.LoadConfiguration(config).Should().BeNull();
    }

    [Fact]
    public void Still_expands_entities_declared_in_the_file_itself()
    {
        var config = Write("App.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE configuration [ <!ENTITY lang "fr-FR"> ]>
            <configuration>
              <specFlow>
                <language feature="&lang;" />
              </specFlow>
            </configuration>
            """);

        var json = JsonDocument.Parse(LegacyAppConfigLoader.LoadConfiguration(config)!).RootElement;

        json.GetProperty("feature").GetProperty("featureLanguage").GetString().Should().Be("fr-FR");
    }

    [Fact]
    public void Never_reads_an_external_entity()
    {
        var secret = Write("secret.txt", "TOP-SECRET-VALUE");
        var config = Write("App.config", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE configuration [ <!ENTITY ext SYSTEM "{new Uri(secret.FullName).AbsoluteUri}"> ]>
            <configuration>
              <specFlow>
                <bindingCulture name="&ext;" />
              </specFlow>
            </configuration>
            """);

        // Either the reference is left unresolved or loading fails; the file's content must never appear.
        string? result = null;
        try { result = LegacyAppConfigLoader.LoadConfiguration(config); }
        catch (XmlException) { }
        (result ?? string.Empty).Should().NotContain("TOP-SECRET-VALUE");
    }
}
