using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// A browser that runs elsewhere, such as at a service for browsers or on another machine: <c>environment.Services["browser"] = new RemoteBrowser("wss://...")</c>.
/// </summary>
/// <remarks>
/// What it may reach and who can look at it is up to where it runs: the limits of the environment do not hold for it. The address is often a key to it, so it is in no message and in no log.
/// It gives and takes no files.
/// </remarks>
/// <param name="Address">
/// Its WebSocket (<c>ws://</c>, <c>wss://</c>), or for a browser with CDP the address it answers on (<c>http://host:9222</c>), which names the WebSocket.
/// </param>
public sealed record RemoteBrowser(string Address) : ServiceDefinition<IBrowser>
{
    /// <summary>CDP for Chrome, Edge and what is made of them; BiDi for Firefox.</summary>
    public BrowserProtocol Protocol { get; init; } = BrowserProtocol.Cdp;

    public override string? Feature => "browser";

    /// <summary>Without the address, as records print what they have.</summary>
    public override string ToString() => $"{nameof(RemoteBrowser)} {{ {Protocol} }}";

    public override async ValueTask<IBrowser> StartAsync(IServiceStart start, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(Address, UriKind.Absolute, out var at) || at.Scheme is not ("ws" or "wss" or "http" or "https")) throw Failed("The address of the remote browser is none: it begins with ws://, wss://, http:// or https://.");
        var socket = new ClientWebSocket();
        try
        {
            if (at.Scheme is "http" or "https")
            {
                if (Protocol == BrowserProtocol.Bidi) throw Failed("A remote browser with BiDi is given by the address of its WebSocket.");
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                using var version = JsonDocument.Parse(await http.GetStringAsync(new Uri(at, "/json/version" + at.Query), cancellationToken).ConfigureAwait(false));
                var named = new Uri(version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!);
                // It names itself as it sees itself, often as localhost. It is where it was asked.
                at = new UriBuilder(named) { Scheme = at.Scheme == "https" ? "wss" : "ws", Host = at.Host, Port = at.Port }.Uri;
            }
            await socket.ConnectAsync(at, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or JsonException or KeyNotFoundException or UriFormatException or ArgumentNullException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw Failed($"The remote browser at {at.Host} cannot be reached: {Plain(e)}");
        }
        catch { socket.Dispose(); throw; }

        var browser = new Remote(Protocol, socket);
        try
        {
            await browser.GreetAsync(cancellationToken).ConfigureAwait(false);
            return browser;
        }
        catch
        {
            await browser.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        static AgentEnvironmentException Failed(string why) => new(EnvironmentErrorCodes.Lost, why);
        // Words of others can have the whole address in them.
        static string Plain(Exception e) => e is HttpRequestException { StatusCode: { } status } ? $"it answered {(int)status}." : e is WebSocketException { InnerException: System.Net.Http.HttpRequestException } or HttpRequestException ? "nobody answers there." : "it does not answer as a browser does.";
    }

    private sealed class Remote(BrowserProtocol protocol, ClientWebSocket socket) : StartedBrowser(protocol, null, static () => Task.FromResult("the connection to the remote browser ended."))
    {
        private byte[] _buffer = new byte[1 << 16];

        public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            // Not the caller's token: half a message would end the connection for everybody.
            try { await socket.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { throw new IOException("the connection to the remote browser ended.", e); }
        }

        protected override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            while (true)
            {
                var length = 0;
                while (true)
                {
                    if (length == _buffer.Length) Array.Resize(ref _buffer, 2 * _buffer.Length);
                    ValueWebSocketReceiveResult got;
                    try { got = await socket.ReceiveAsync(_buffer.AsMemory(length), cancellationToken).ConfigureAwait(false); }
                    catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { yield break; }
                    if (got.MessageType == WebSocketMessageType.Close) yield break;
                    length += got.Count;
                    if (got.EndOfMessage) break;
                }
                yield return _buffer.AsMemory(0, length);
            }
        }

        protected override async ValueTask CloseAsync()
        {
            using var most = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { if (socket.State == WebSocketState.Open) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, most.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
            socket.Dispose();
        }
    }
}
