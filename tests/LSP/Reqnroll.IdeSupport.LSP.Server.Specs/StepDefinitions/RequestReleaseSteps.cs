using AwesomeAssertions;
using Newtonsoft.Json.Linq;
using Reqnroll;
using Reqnroll.IdeSupport.LSP.Server.Specs.Support;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.StepDefinitions;

[Binding]
public sealed class RequestReleaseSteps
{
    private readonly LspScenarioContext _ctx;

    public RequestReleaseSteps(LspScenarioContext ctx) => _ctx = ctx;

    [When(@"(\d+) ""(.*)"" requests are sent one after another")]
    public async Task WhenRequestsAreSentOneAfterAnother(int count, string method)
    {
        for (var i = 0; i < count; i++)
            await SendAsync(method);
    }

    [When(@"(\d+) ""(.*)"" requests are sent without waiting for answers")]
    public async Task WhenRequestsAreSentWithoutWaiting(int count, string method)
        => await Task.WhenAll(Enumerable.Range(0, count).Select(_ => SendAsync(method)));

    [Then("the server releases every answered request")]
    public async Task ThenTheServerReleasesEveryAnsweredRequest()
    {
        // An answer is written just before OmniSharp marks the request complete, so sweep again
        // until the last ones have been marked.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        _ctx.Harness.SweepAnsweredRequests();
        while (_ctx.Harness.HeldRequestCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            _ctx.Harness.SweepAnsweredRequests();
        }

        _ctx.Harness.HeldRequestCount.Should().Be(0);
    }

    private Task<JToken> SendAsync(string method)
    {
        var uri = _ctx.UriFor(method.EndsWith("references") ? "Steps.cs" : "a.feature");
        var start = new { line = 0, character = 0 };
        return _ctx.Harness.Client.SendRequest(method, new
            {
                textDocument = new { uri = uri.ToString() },
                position = start,
                context = new { includeDeclaration = false }
            })
            .Returning<JToken>(CancellationToken.None);
    }
}
