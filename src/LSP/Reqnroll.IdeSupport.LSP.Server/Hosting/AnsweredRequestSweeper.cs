using System.Reflection;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Server;
using Reqnroll.IdeSupport.Common.Logging;

namespace Reqnroll.IdeSupport.LSP.Server.Hosting;

/// <summary>
/// Works around OmniSharp/csharp-language-server-protocol#1262. OmniSharp starts a request and only
/// then records it and subscribes to its completion, so a request that completes synchronously stays
/// in its request table for the life of the process. This periodically removes the completed entries.
/// </summary>
/// <remarks>
/// It deliberately leaves request dispatch alone. Making requests complete asynchronously also stops
/// the leak, but then a following <c>didChange</c> cancels them with <c>ContentModified</c>.
/// It reads private members of OmniSharp 0.19.9; <c>RequestRelease.feature</c> fails if they move.
/// Remove once the library releases the fix.
/// </remarks>
public sealed class AnsweredRequestSweeper : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private static readonly FieldInfo? DisposedField =
        typeof(RequestInvocationHandle).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly IIdeSupportLogger _logger;
    private ConcurrentDictionary<object, RequestInvocationHandle>? _requests;
    private Timer? _timer;

    /// <summary>Initializes a new instance of the <see cref="AnsweredRequestSweeper"/> class.</summary>
    public AnsweredRequestSweeper(IIdeSupportLogger logger)
    {
        _logger = logger;
    }

    /// <summary>Starts sweeping the request table of <paramref name="server"/>.</summary>
    public void Start(object server)
    {
        var connection = Read(server as LanguageServer, typeof(LanguageServer), "_connection");
        var inputHandler = Read(connection, connection?.GetType(), "_inputHandler");

        if (Read(inputHandler, inputHandler?.GetType(), "_requests") is not ConcurrentDictionary<object, RequestInvocationHandle> requests
            || DisposedField is null)
        {
            _logger.LogWarning("OmniSharp's request table was not found; answered requests will not be released.");
            return;
        }

        Start(requests);
    }

    internal void Start(ConcurrentDictionary<object, RequestInvocationHandle> requests)
    {
        _requests = requests;
        _timer?.Dispose();
        _timer = new Timer(_ => Sweep(), null, Interval, Interval);
    }

    /// <summary>Removes the completed requests and returns how many there were. In-flight requests stay, so they can still be cancelled.</summary>
    public int Sweep()
    {
        if (_requests is null || DisposedField is null)
            return 0;

        var removed = 0;
        foreach (var entry in _requests)
        {
            // Removing by key and value cannot take out a newer request that reused the id.
            if (DisposedField.GetValue(entry.Value) is true && _requests.TryRemove(entry))
                removed++;
        }

        return removed;
    }

    /// <inheritdoc/>
    public void Dispose() => _timer?.Dispose();

    private static object? Read(object? owner, Type? declaringType, string field) =>
        owner is null
            ? null
            : declaringType?.GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner);
}
