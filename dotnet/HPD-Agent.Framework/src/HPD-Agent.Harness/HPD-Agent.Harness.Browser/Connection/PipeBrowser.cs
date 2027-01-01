using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>A Chromium browser at the other end of a pipe (<c>--remote-debugging-pipe</c>): messages with a zero byte after each.</summary>
/// <param name="why">Asked once when the pipe has ended.</param>
internal sealed class PipeBrowser(Stream pipe, IBrowserFiles? files, Func<Task<string>> why) : IBrowser
{
    private static readonly TimeSpan GreetingTime = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _buffer = new byte[1 << 16];
    private ReadOnlyMemory<byte> _unread;
    private int _disposed;

    public BrowserProtocol Protocol => BrowserProtocol.Cdp;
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
            try { await SendAsync("""{"id":0,"method":"Browser.getVersion"}"""u8.ToArray(), timeout.Token).ConfigureAwait(false); }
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
            return JsonElement.ParseValue(ref reader).TryGetProperty("id", out var id) && id.GetInt64() == 0;
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(message.Length + 1);
        try
        {
            message.CopyTo(bytes);
            bytes[message.Length] = 0;
            await pipe.WriteAsync(bytes.AsMemory(0, message.Length + 1), cancellationToken).ConfigureAwait(false);
            await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var held = new ArrayBufferWriter<byte>();
        while (true)
        {
            if (_unread.Span.IndexOf((byte)0) is var end and >= 0)
            {
                var last = _unread[..end];
                _unread = _unread[(end + 1)..];
                if (held.WrittenCount == 0) yield return last;
                else
                {
                    held.Write(last.Span);
                    yield return held.WrittenMemory;
                    // One large picture does not keep its memory for good.
                    if (held.Capacity > 1 << 20) held = new(); else held.ResetWrittenCount();
                }

                continue;
            }

            held.Write(_unread.Span);
            _unread = default;
            int read;
            try { read = await pipe.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { read = 0; }
            if (read == 0) break;
            _unread = _buffer.AsMemory(0, read);
        }

        _ended.TrySetResult(Volatile.Read(ref _disposed) != 0 ? "it was closed." : await why().ConfigureAwait(false));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ended.TrySetResult("it was closed.");
        await pipe.DisposeAsync().ConfigureAwait(false);
    }
}
