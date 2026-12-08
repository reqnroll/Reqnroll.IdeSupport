using AwesomeAssertions;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll;
using Reqnroll.IdeSupport.LSP.Server.Specs.Support;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.StepDefinitions;

[Binding]
public sealed class RequestDeliverySteps
{
    private readonly LspScenarioContext _ctx;
    private Task? _pendingCommand;
    private Task<CompletionList?>? _pendingCompletion;

    public RequestDeliverySteps(LspScenarioContext ctx) => _ctx = ctx;

    [Given("the client withholds its replies to {string} requests")]
    public async Task GivenTheClientWithholdsItsReplies(string method)
    {
        method.Should().Be("workspace/applyEdit", "it is the only reply the harness can withhold");
        await _ctx.EnsureStartedAsync().ConfigureAwait(false);
        _ctx.Harness.HoldApplyEditReplies();
    }

    [When("the toggle comment command is left waiting for \"(.*)\"")]
    public async Task WhenTheToggleCommentCommandIsLeftWaiting(string fileName)
    {
        _pendingCommand = _ctx.Harness.Client.RequestCommandAsync(new ExecuteCommandParams
        {
            Command = "reqnroll.toggleComment",
            Arguments = new JArray(_ctx.UriFor(fileName).ToString(), 0, 0)
        });

        var edit = await _ctx.Harness.WaitForApplyEditAsync().ConfigureAwait(false);
        edit.Should().NotBeNull("the command should now be waiting for the reply to its edit");
    }

    [When("a completion request is sent for \"(.*)\" without awaiting it")]
    public void WhenACompletionRequestIsSent(string fileName)
        => _pendingCompletion = _ctx.Harness.Client.RequestCompletionAsync(_ctx.UriFor(fileName), 0, 0);

    [When("\"(.*)\" is edited behind the pending completion request")]
    public void WhenTheFileIsEdited(string fileName)
        => _ctx.Harness.Client.ChangeDocument(_ctx.UriFor(fileName), 2, "Feature: Calculator\n");

    [When("the client sends its withheld replies")]
    public void WhenTheClientSendsItsWithheldReplies()
        => _ctx.Harness.ReleaseApplyEditReplies();

    [Then("the pending completion request is answered")]
    public async Task ThenThePendingCompletionRequestIsAnswered()
    {
        var timeout = TimeSpan.FromSeconds(10);
        await _pendingCommand!.WaitAsync(timeout).ConfigureAwait(false);
        var completions = await _pendingCompletion!.WaitAsync(timeout).ConfigureAwait(false);
        completions.Should().NotBeNull();
    }
}
