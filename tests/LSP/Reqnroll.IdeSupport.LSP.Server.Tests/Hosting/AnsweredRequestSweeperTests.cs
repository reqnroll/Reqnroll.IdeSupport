using System.Collections.Concurrent;
using AwesomeAssertions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Xunit;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Hosting;

public sealed class AnsweredRequestSweeperTests : IDisposable
{
    private readonly ConcurrentDictionary<object, RequestInvocationHandle> _requests = new();
    private readonly AnsweredRequestSweeper _sut = new(Substitute.For<IIdeSupportLogger>());

    public void Dispose() => _sut.Dispose();

    private RequestInvocationHandle Track(long id)
    {
        var handle = new RequestInvocationHandle(new Request(id, "textDocument/completion", null));
        _requests[id] = handle;
        return handle;
    }

    [Fact]
    public void Removes_completed_requests_and_keeps_the_ones_in_flight()
    {
        Track(1).Dispose();
        var inFlight = Track(2);
        _sut.Start(_requests);

        var removed = _sut.Sweep();

        removed.Should().Be(1);
        _requests.Values.Should().ContainSingle().Which.Should().BeSameAs(inFlight);
    }

    [Fact]
    public void Does_nothing_before_it_is_started()
    {
        Track(1).Dispose();

        _sut.Sweep().Should().Be(0);
        _requests.Should().HaveCount(1);
    }
}
