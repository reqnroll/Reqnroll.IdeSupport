using Microsoft.VisualStudio.Language.CodeLens;
using Microsoft.VisualStudio.Language.CodeLens.Remoting;
using Reqnroll.IdeSupport.VisualStudio.HookCodeLens;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.HookCodeLens;

/// <summary>
/// A failed callback from the CodeLens host into <c>devenv.exe</c> leaves the hook lens empty; these
/// tests pin that the data point still returns an empty result rather than throwing, and that the
/// failure is logged so the missing lens can be explained from the log.
/// </summary>
public class HookCodeLensDataPointTests
{
    private const string FileUri = "file:///C:/repo/Features/Calculator.feature";
    private const int Line = 3;
    private static readonly CodeLensDescriptorContext Context = new(applicableSpan: null, properties: new Dictionary<object, object>());

    private readonly ICodeLensCallbackService _callbackService = Substitute.For<ICodeLensCallbackService>();
    private readonly List<LogMessage> _logged = new();

    private HookCodeLensDataPoint CreateSut()
    {
        var logger = Substitute.For<IIdeSupportLogger>();
        logger.Level.Returns(TraceLevel.Verbose);
        logger.When(l => l.Log(Arg.Any<LogMessage>())).Do(call => _logged.Add(call.Arg<LogMessage>()));
        return new HookCodeLensDataPoint(new CodeLensDescriptor(), _callbackService, FileUri, Line, isStepHooksLens: false, logger);
    }

    private void LensesCallbackReturns(Task<IReadOnlyList<HookFeatureLensEntry>> result) =>
        _callbackService
            .InvokeAsync<IReadOnlyList<HookFeatureLensEntry>>(
                Arg.Any<IAsyncCodeLensDataPoint>(), HookCodeLensCallbackListener.GetLensesMethod,
                Arg.Any<IReadOnlyList<object>>(), Arg.Any<CancellationToken>())
            .Returns(result);

    private void DetailsCallbackReturns(Task<IReadOnlyList<HookDetailEntry>> result) =>
        _callbackService
            .InvokeAsync<IReadOnlyList<HookDetailEntry>>(
                Arg.Any<IAsyncCodeLensDataPoint>(), HookCodeLensCallbackListener.GetHookDetailsMethod,
                Arg.Any<IReadOnlyList<object>>(), Arg.Any<CancellationToken>())
            .Returns(result);

    [Fact]
    public async Task Failed_lenses_callback_returns_an_empty_lens_and_logs_a_warning()
    {
        LensesCallbackReturns(Task.FromException<IReadOnlyList<HookFeatureLensEntry>>(
            new InvalidOperationException("callback broke")));

        var result = await CreateSut().GetDataAsync(Context, CancellationToken.None);

        result.Description.Should().BeEmpty();
        var warning = _logged.Should().ContainSingle(m => m.Level == TraceLevel.Warning).Subject;
        warning.Message.Should().Contain(HookCodeLensCallbackListener.GetLensesMethod)
            .And.Contain(FileUri)
            .And.Contain("callback broke");
    }

    [Fact]
    public async Task Failed_details_callback_still_renders_the_lens_and_logs_a_warning()
    {
        LensesCallbackReturns(Task.FromResult<IReadOnlyList<HookFeatureLensEntry>>(new[]
        {
            new HookFeatureLensEntry(Line, "2 hooks", Line, 0, OwnLevelOnly: true, AlwaysShowPicker: false),
        }));
        DetailsCallbackReturns(Task.FromException<IReadOnlyList<HookDetailEntry>>(
            new InvalidOperationException("details broke")));

        var sut = CreateSut();
        var result = await sut.GetDataAsync(Context, CancellationToken.None);
        var details = await sut.GetDetailsAsync(Context, CancellationToken.None);

        result.Description.Should().Be("2 hooks");
        details.Entries.Should().BeEmpty();
        var warning = _logged.Should().ContainSingle(m => m.Level == TraceLevel.Warning).Subject;
        warning.Message.Should().Contain(HookCodeLensCallbackListener.GetHookDetailsMethod)
            .And.Contain("details broke");
    }

    [Fact]
    public async Task Cancelled_callback_is_not_logged_as_a_warning()
    {
        LensesCallbackReturns(Task.FromException<IReadOnlyList<HookFeatureLensEntry>>(
            new OperationCanceledException()));

        var result = await CreateSut().GetDataAsync(Context, CancellationToken.None);

        result.Description.Should().BeEmpty();
        _logged.Should().NotContain(m => m.Level <= TraceLevel.Warning);
        _logged.Should().Contain(m => m.Level == TraceLevel.Verbose && m.Message.Contains("cancelled"));
    }
}
