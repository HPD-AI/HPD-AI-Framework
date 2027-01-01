using System.Buffers;
using System.Runtime.CompilerServices;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>A Chromium browser at the other end of a pipe (<c>--remote-debugging-pipe</c>): messages with a zero byte after each.</summary>
/// <param name="why">Asked once when the pipe has ended.</param>
internal sealed class PipeBrowser(Stream pipe, IBrowserFiles? files, Func<Task<string>> why) : StartedBrowser(BrowserProtocol.Cdp, files, why)
{
    private readonly byte[] _buffer = new byte[1 << 16];
    private ReadOnlyMemory<byte> _unread;

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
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

    protected override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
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
    }

    protected override ValueTask CloseAsync() => pipe.DisposeAsync();
}
