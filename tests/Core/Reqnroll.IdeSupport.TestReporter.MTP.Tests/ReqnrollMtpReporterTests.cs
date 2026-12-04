using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Testing.Platform.Services;
using Microsoft.Testing.Platform.TestHost;

namespace Reqnroll.IdeSupport.TestReporter.MTP.Tests;

/// <summary>
/// Covers <see cref="ReqnrollMtpReporter.FormatRunComplete"/> directly — the <c>runComplete</c> NDJSON
/// line's <c>canceled</c> field must reflect <c>ITestSessionContext.CancellationToken.IsCancellationRequested</c>,
/// not a hardcoded <c>false</c> — and how disposal interacts with the end-of-session hook.
/// </summary>
public class ReqnrollMtpReporterTests
{
    [Fact]
    public void FormatRunComplete_reports_canceled_true_when_cancellation_was_requested()
    {
        var reporter = new ReqnrollMtpReporter();

        var line = reporter.FormatRunComplete(canceled: true);

        var json = JsonDocument.Parse(line).RootElement;
        json.GetProperty("type").GetString().Should().Be("runComplete");
        json.GetProperty("canceled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void FormatRunComplete_reports_canceled_false_when_cancellation_was_not_requested()
    {
        var reporter = new ReqnrollMtpReporter();

        var line = reporter.FormatRunComplete(canceled: false);

        var json = JsonDocument.Parse(line).RootElement;
        json.GetProperty("canceled").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void FormatRunComplete_always_reports_aborted_false()
    {
        // A genuine abort (host process crashed/killed) means OnTestSessionFinishingAsync never runs —
        // see FormatRunComplete's own doc comment. This locks in that "aborted" stays false rather than
        // some future edit inventing a signal that doesn't exist at this call site.
        var reporter = new ReqnrollMtpReporter();

        var line = reporter.FormatRunComplete(canceled: false);

        JsonDocument.Parse(line).RootElement.GetProperty("aborted").GetBoolean().Should().BeFalse();
    }

    private sealed class SessionContext : ITestSessionContext
    {
        public SessionUid SessionUid { get; } = new("session-1");
        public CancellationToken CancellationToken => CancellationToken.None;
    }

    /// <summary>Accepts one connection and collects every line until the peer closes.</summary>
    private static (TcpListener Listener, string Endpoint, Task<List<string>> Lines) Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var lines = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
            var received = new List<string>();
            while (await reader.ReadLineAsync() is { } line) received.Add(line);
            return received;
        });
        return (listener, endpoint, lines);
    }

    private static string TypeOf(string line) => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()!;

    [Fact]
    public async Task Disposing_after_the_session_finished_keeps_the_runComplete_line_and_does_not_throw()
    {
        var (listener, endpoint, linesTask) = Listen();
        using var _ = listener;
        var reporter = new ReqnrollMtpReporter(() => endpoint);
        var session = new SessionContext();

        await reporter.OnTestSessionStartingAsync(session);
        await reporter.OnTestSessionFinishingAsync(session);
        // MTP disposes its data consumers after the session, possibly more than once.
        reporter.Dispose();
        reporter.Dispose();

        var lines = await linesTask.WaitAsync(TimeSpan.FromSeconds(10));
        lines.Select(TypeOf).Should().Equal("hello", "runComplete");
    }

    [Fact]
    public async Task Disposing_a_session_that_never_finished_closes_the_connection()
    {
        var (listener, endpoint, linesTask) = Listen();
        using var _ = listener;
        var reporter = new ReqnrollMtpReporter(() => endpoint);

        await reporter.OnTestSessionStartingAsync(new SessionContext());
        reporter.Dispose();

        // The IDE sees the connection end without a runComplete line, which it treats as an aborted run.
        var lines = await linesTask.WaitAsync(TimeSpan.FromSeconds(10));
        lines.Select(TypeOf).Should().Equal("hello");
    }
}
