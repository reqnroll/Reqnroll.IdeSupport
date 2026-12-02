using ReqnrollConnector.Utils;

namespace Reqnroll.IdeSupport.LSP.Connector.Tests.Utils;

/// <summary>
/// <see cref="FileDetails"/> seals its <c>ToString</c>, so a derived record prints only the path
/// instead of a synthesized dump of every member.
/// </summary>
public class FileDetailsTests
{
    private sealed record FileWithPayload : FileDetails
    {
        public FileWithPayload(FileDetails original, string payload) : base(original) => Payload = payload;

        public string Payload { get; }
    }

    [Fact]
    public void ToString_returns_the_full_path()
    {
        var details = FileDetails.FromPath(Path.Combine(Path.GetTempPath(), "Bindings.dll"));

        details.ToString().Should().Be(details.FullName);
    }

    [Fact]
    public void Derived_record_prints_only_the_path()
    {
        var details = FileDetails.FromPath(Path.Combine(Path.GetTempPath(), "Bindings.dll"));

        var derived = new FileWithPayload(details, "PayloadMarker");

        derived.ToString().Should().Be(details.FullName);
    }
}
