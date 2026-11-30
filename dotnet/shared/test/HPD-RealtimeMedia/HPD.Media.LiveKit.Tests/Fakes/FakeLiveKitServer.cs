#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;

namespace HPD.Media.LiveKit.Tests.Fakes;

/// <summary>An HTTP request the fake server received.</summary>
internal sealed record FakeHttpRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>Gets the raw <c>join_request</c> query value (URL-decoded), or null.</summary>
    public string? JoinRequestParameter
    {
        get
        {
            foreach (string pair in Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                if (equals > 0 && pair[..equals] == "join_request")
                {
                    return Uri.UnescapeDataString(pair[(equals + 1)..]);
                }
            }

            return null;
        }
    }

    /// <summary>Decodes the join request as the server does.</summary>
    public JoinRequest DecodeJoinRequest() => LiveKitJoinRequestEncoding.Decode(JoinRequestParameter ?? throw new InvalidOperationException("No join_request."));

    public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out string? value) ? value : null;
}

/// <summary>An HTTP answer of the fake server.</summary>
internal sealed record FakeHttpReply(int Status, string Body);

/// <summary>
/// An in-process LiveKit signal server for tests: HTTP over a loopback <see cref="TcpListener"/>, <c>/rtc/v1/validate</c>
/// answered by <see cref="Validate"/>, <c>/rtc/v1</c> upgraded to a server-side WebSocket (or rejected by
/// <see cref="RejectUpgrade"/>), and each upgraded connection handed out as a <see cref="FakeSignalSession"/> that scripts
/// the server's side.
/// </summary>
internal sealed class FakeLiveKitServer : IAsyncDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener listener;
    private readonly Channel<FakeSignalSession> sessions = Channel.CreateUnbounded<FakeSignalSession>();
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentBag<FakeSignalSession> all = [];
    private readonly Task acceptLoop;

    public FakeLiveKitServer()
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptLoop = AcceptLoopAsync();
    }

    /// <summary>Gets the server URL (<c>ws://127.0.0.1:port</c>).</summary>
    public Uri Url => new($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");

    /// <summary>Gets every HTTP request received, in order.</summary>
    public ConcurrentQueue<FakeHttpRequest> Requests { get; } = new();

    /// <summary>Gets or sets a function that rejects an upgrade with an HTTP reply, or returns null to accept it.</summary>
    public Func<FakeHttpRequest, FakeHttpReply?>? RejectUpgrade { get; set; }

    /// <summary>Gets or sets the answer to <c>/rtc/v1/validate</c>.</summary>
    public Func<FakeHttpRequest, FakeHttpReply> Validate { get; set; } = _ => new FakeHttpReply(200, "success");

    /// <summary>Gets or sets a value indicating whether sessions answer <c>ping_req</c> with <c>pong_resp</c>.</summary>
    public bool AnswerPings { get; set; } = true;

    /// <summary>Waits for the next upgraded signal connection.</summary>
    public async Task<FakeSignalSession> AcceptAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await sessions.Reader.ReadAsync(cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        try
        {
            await acceptLoop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        foreach (FakeSignalSession session in all)
        {
            session.Abort();
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        NetworkStream stream = client.GetStream();
        try
        {
            FakeHttpRequest? request = await ReadRequestAsync(stream);
            if (request is null)
            {
                client.Dispose();
                return;
            }

            Requests.Enqueue(request);
            if (request.Path.EndsWith("/rtc/v1/validate", StringComparison.Ordinal))
            {
                await WriteReplyAsync(stream, Validate(request));
                client.Dispose();
                return;
            }

            FakeHttpReply? rejection = request.Path.EndsWith("/rtc/v1", StringComparison.Ordinal)
                ? RejectUpgrade?.Invoke(request)
                : new FakeHttpReply(404, "not found");
            if (rejection is not null)
            {
                await WriteReplyAsync(stream, rejection);
                client.Dispose();
                return;
            }

            string key = request.Header("sec-websocket-key") ?? "";
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
            byte[] head = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
            await stream.WriteAsync(head);
            WebSocket socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
            var session = new FakeSignalSession(this, socket, client, request);
            all.Add(session);
            await sessions.Writer.WriteAsync(session);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            client.Dispose();
        }
    }

    private static async Task<FakeHttpRequest?> ReadRequestAsync(NetworkStream stream)
    {
        var header = new List<byte>(1024);
        byte[] one = new byte[1];
        while (header.Count < 64 * 1024)
        {
            int read = await stream.ReadAsync(one);
            if (read == 0)
            {
                return null;
            }

            header.Add(one[0]);
            int n = header.Count;
            if (n >= 4 && header[n - 4] == '\r' && header[n - 3] == '\n' && header[n - 2] == '\r' && header[n - 1] == '\n')
            {
                break;
            }
        }

        string[] lines = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] requestLine = lines[0].Split(' ');
        string target = requestLine[1];
        int query = target.IndexOf('?');
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
            }
        }

        return new FakeHttpRequest(requestLine[0], query < 0 ? target : target[..query], query < 0 ? "" : target[query..], headers);
    }

    private static async Task WriteReplyAsync(NetworkStream stream, FakeHttpReply reply)
    {
        byte[] body = Encoding.UTF8.GetBytes(reply.Body);
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {reply.Status} {ReasonPhrase(reply.Status)}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status"
    };
}

/// <summary>The server's side of one signal connection: what the client sent, and messages to send it.</summary>
internal sealed class FakeSignalSession
{
    private readonly FakeLiveKitServer server;
    private readonly WebSocket socket;
    private readonly TcpClient client;
    private readonly Channel<SignalRequest> received = Channel.CreateUnbounded<SignalRequest>();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private int pings;

    public FakeSignalSession(FakeLiveKitServer server, WebSocket socket, TcpClient client, FakeHttpRequest request)
    {
        this.server = server;
        this.socket = socket;
        this.client = client;
        Request = request;
        Join = request.DecodeJoinRequest();
        Completion = ReceiveLoopAsync();
    }

    /// <summary>Gets the upgrade request.</summary>
    public FakeHttpRequest Request { get; }

    /// <summary>Gets the decoded join request.</summary>
    public JoinRequest Join { get; }

    /// <summary>Gets or sets a callback that sees every request (other than pings) as it arrives, before it is queued.</summary>
    public Action<SignalRequest>? OnRequest { get; set; }

    /// <summary>Gets the number of pings received.</summary>
    public int Pings => Volatile.Read(ref pings);

    /// <summary>Gets the last ping received, or null.</summary>
    public Ping? LastPing { get; private set; }

    /// <summary>Gets the requests that <see cref="NextAsync"/> skipped, in order.</summary>
    public ConcurrentQueue<SignalRequest> Skipped { get; } = new();

    /// <summary>Gets a task that completes with the close status when the client's side closed or the connection broke.</summary>
    public Task<WebSocketCloseStatus?> Completion { get; }

    /// <summary>Sends one response as one binary message.</summary>
    public Task SendAsync(SignalResponse response) => SendRawAsync(response.ToByteArray(), WebSocketMessageType.Binary);

    /// <summary>Sends raw bytes as one message of the given type.</summary>
    public async Task SendRawAsync(byte[] data, WebSocketMessageType type)
    {
        await sendGate.WaitAsync();
        try
        {
            await socket.SendAsync(data, type, endOfMessage: true, CancellationToken.None);
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>Reads the next request of the given kind; requests of other kinds are skipped into <see cref="Skipped"/>.</summary>
    public async Task<SignalRequest> NextAsync(SignalRequest.MessageOneofCase kind, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            SignalRequest next;
            try
            {
                next = await received.Reader.ReadAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No {kind} request arrived; skipped: {string.Join(", ", Skipped.Select(s => s.MessageCase))}.");
            }
            catch (ChannelClosedException)
            {
                throw new TimeoutException($"The connection closed before a {kind} request arrived.");
            }

            if (next.MessageCase == kind)
            {
                return next;
            }

            Skipped.Enqueue(next);
        }
    }

    /// <summary>Returns true when a request of the given kind arrives within <paramref name="within"/>.</summary>
    public async Task<bool> ArrivesAsync(SignalRequest.MessageOneofCase kind, TimeSpan within)
    {
        try
        {
            await NextAsync(kind, within);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Closes the connection with a close handshake.</summary>
    public async Task CloseAsync(WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure)
    {
        await sendGate.WaitAsync();
        try
        {
            await socket.CloseOutputAsync(status, "", CancellationToken.None);
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>Drops the connection.</summary>
    public void Abort()
    {
        socket.Abort();
        client.Dispose();
    }

    private async Task<WebSocketCloseStatus?> ReceiveLoopAsync()
    {
        await Task.Yield();
        byte[] buffer = new byte[1 << 20];
        try
        {
            while (true)
            {
                int length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            await sendGate.WaitAsync();
                            try
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                            }
                            finally
                            {
                                sendGate.Release();
                            }
                        }

                        return socket.CloseStatus;
                    }

                    length += result.Count;
                }
                while (!result.EndOfMessage);

                SignalRequest request = SignalRequest.Parse(buffer.AsSpan(0, length));
                if (request.PingReq is { } ping)
                {
                    Interlocked.Increment(ref pings);
                    LastPing = ping;
                    if (server.AnswerPings)
                    {
                        await SendAsync(new SignalResponse { PongResp = new Pong { LastPingTimestamp = ping.Timestamp, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } });
                    }

                    continue;
                }

                OnRequest?.Invoke(request);
                await received.Writer.WriteAsync(request);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            received.Writer.TryComplete();
        }
    }
}
