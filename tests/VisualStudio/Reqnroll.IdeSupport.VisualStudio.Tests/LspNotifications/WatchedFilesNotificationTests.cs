using Newtonsoft.Json.Linq;
using Reqnroll.IdeSupport.VisualStudio.Extension.LspNotifications;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.LspNotifications;

public class WatchedFilesNotificationTests
{
    [Fact]
    public void The_params_list_each_file_as_a_uri_with_its_LSP_change_type()
    {
        var json = WatchedFilesNotification.SerializeParams(new[]
        {
            new WatchedFileChange(@"C:\repo\My Specs #1\reqnroll.json", WatchedFileChangeType.Created),
            new WatchedFileChange(@"C:\repo\Specs\specsync.json", WatchedFileChangeType.Changed),
            new WatchedFileChange(@"C:\repo\Specs\App.config", WatchedFileChangeType.Deleted),
        });

        var changes = (JArray)JObject.Parse(json)["changes"]!;
        changes.Select(c => ((string)c["uri"]!, (int)c["type"]!)).Should().Equal(
            ("file:///C:/repo/My%20Specs%20%231/reqnroll.json", 1),
            ("file:///C:/repo/Specs/specsync.json", 2),
            ("file:///C:/repo/Specs/App.config", 3));
    }
}
