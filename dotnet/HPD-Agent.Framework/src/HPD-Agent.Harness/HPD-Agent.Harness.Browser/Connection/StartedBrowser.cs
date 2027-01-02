using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>A browser that one of our services started: what is the same whatever its messages travel over.</summary>
/// <param name="why">Asked once when its messages have ended.</param>
internal abstract class StartedBrowser(BrowserProtocol protocol, IBrowserFiles? files, Func<Task<string>> why) : IBrowser
{
    internal static readonly TimeSpan GreetingTime = TimeSpan.FromSeconds(60);

    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public BrowserProtocol Protocol => protocol;
    public BrowserOwner Owner => BrowserOwner.Agents;
    public IBrowserFiles? Files => files;
    public Task<string> Ended => _ended.Task;

    /// <summary>Returns when the browser answers, so that one that does not start fails its service and not the first action.</summary>
    public async Task GreetAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(GreetingTime);
        try
        {
            // BrowserClient counts from 1.
            var hello = protocol == BrowserProtocol.Cdp ? """{"id":0,"method":"Browser.getVersion"}"""u8 : """{"id":0,"method":"session.status","params":{}}"""u8;
            try { await SendAsync(hello.ToArray(), timeout.Token).ConfigureAwait(false); }
            catch (IOException) { }                   // it is gone; the reading says why
            await foreach (var message in ReadAsync(timeout.Token).ConfigureAwait(false))
                if (Answers(message.Span)) return;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost, $"The browser did not answer within {GreetingTime.TotalSeconds:0} seconds.");
        }

        throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost, $"The browser did not start: {await Ended.ConfigureAwait(false)}");

        static bool Answers(ReadOnlySpan<byte> message)
        {
            var reader = new Utf8JsonReader(message);
            return JsonElement.ParseValue(ref reader).TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == 0;
        }
    }

    public abstract ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var message in ReceiveAsync(cancellationToken).ConfigureAwait(false)) yield return message;
        _ended.TrySetResult(Volatile.Read(ref _disposed) != 0 ? "it was closed." : await why().ConfigureAwait(false));
    }

    /// <summary>The messages until there are no more. Asked again, it goes on where it was left.</summary>
    protected abstract IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);

    protected abstract ValueTask CloseAsync();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ended.TrySetResult("it was closed.");
        await CloseAsync().ConfigureAwait(false);
    }
}
