using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Agent.ToolHarness.Browser.Connection;

/// <summary>
/// A browser that listens at a port, as Firefox does, over any stream that leads there: a connection into its sandbox, or the input and
/// output of a program beside it that passes them on.
/// </summary>
internal sealed class SocketBrowser : StartedBrowser
{
    private readonly Stream _stream;
    private readonly WebSocket _socket;
    private byte[] _buffer = new byte[1 << 16];

    private SocketBrowser(BrowserProtocol protocol, Stream stream, WebSocket socket, IBrowserFiles? files, Func<Task<string>> why) : base(protocol, files, why) =>
        (_stream, _socket) = (stream, socket);

    /// <param name="address">The port and the path of the browser's WebSocket; null when the stream says them first, in a line <c>port path</c>.</param>
    /// <exception cref="IOException">It ended, or it is no WebSocket.</exception>
    public static async Task<SocketBrowser> OpenAsync(
        BrowserProtocol protocol, Stream stream, (int Port, string Path)? address, IBrowserFiles? files, Func<Task<string>> why, CancellationToken cancellationToken)
    {
        if (address is null)
        {
            var said = (await LineAsync().ConfigureAwait(false)).Split(' ');
            address = said.Length == 2 && int.TryParse(said[0], out var port) ? (port, said[1]) : throw new IOException("it did not say where it listens.");
        }

        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {address.Value.Path} HTTP/1.1\r\nHost: 127.0.0.1:{address.Value.Port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        var status = await LineAsync().ConfigureAwait(false);
        while (await LineAsync().ConfigureAwait(false) is { Length: > 0 }) { }
        if (!status.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)) throw new IOException($"it refused the connection: {status}.");
        return new(protocol, stream, WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { KeepAliveInterval = TimeSpan.Zero }), files, why);

        // One byte at a time: what follows the last line belongs to the WebSocket.
        async Task<string> LineAsync()
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 1 && line.Length < 4096)
                if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                else line.Append((char)one[0]);
            throw new EndOfStreamException("it ended.");
        }
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        try { await _socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false); }
        catch (WebSocketException e) { throw new IOException(e.Message, e); }
    }

    protected override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            var length = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                if (length == _buffer.Length) Array.Resize(ref _buffer, length * 2);
                try { part = await _socket.ReceiveAsync(_buffer.AsMemory(length), cancellationToken).ConfigureAwait(false); }
                catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { yield break; }
                if (part.MessageType == WebSocketMessageType.Close) yield break;
                length += part.Count;
            } while (!part.EndOfMessage);
            yield return _buffer.AsMemory(0, length);
            // One large picture does not keep its memory for good.
            if (_buffer.Length > 1 << 20) _buffer = new byte[1 << 16];
        }
    }

    protected override async ValueTask CloseAsync()
    {
        _socket.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
