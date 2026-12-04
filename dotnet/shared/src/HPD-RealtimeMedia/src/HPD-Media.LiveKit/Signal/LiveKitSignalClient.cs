using System.Buffers;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using HPD.Media.LiveKit.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.LiveKit.Signal;

/// <summary>Why a <see cref="LiveKitSignalClient"/> closed.</summary>
internal enum LiveKitSignalCloseReason
{
    /// <summary>This side closed it.</summary>
    ClientClosed = 0,

    /// <summary>The server closed it with a close frame.</summary>
    ServerClosed = 1,

    /// <summary>No pong arrived within the server's ping timeout.</summary>
    PingTimeout = 2,

    /// <summary>The server sent a text frame: this client speaks binary protobuf only.</summary>
    TextFrame = 3,

    /// <summary>A message was larger than <see cref="LiveKitSignalOptions.MaxMessageBytes"/>.</summary>
    MessageTooLarge = 4,

    /// <summary>A message was not a valid <c>SignalResponse</c>.</summary>
    MalformedMessage = 5,

    /// <summary>The connection failed underneath (reset, network loss).</summary>
    TransportError = 6
}

/// <summary>How a signal connection ended.</summary>
/// <param name="Reason">Why.</param>
/// <param name="Detail">A description.</param>
internal sealed record LiveKitSignalClosure(LiveKitSignalCloseReason Reason, string Detail)
{
    /// <summary>Gets a value indicating whether the server broke the protocol.</summary>
    public bool IsProtocolError => Reason is LiveKitSignalCloseReason.TextFrame or LiveKitSignalCloseReason.MessageTooLarge or LiveKitSignalCloseReason.MalformedMessage;
}

/// <summary>Configures a <see cref="LiveKitSignalClient"/>.</summary>
internal sealed record LiveKitSignalOptions
{
    /// <summary>Gets the server URL (<c>wss</c>, <c>ws</c>, <c>https</c> or <c>http</c>), optionally with a path prefix.</summary>
    public required Uri Url { get; init; }

    /// <summary>Gets the access token, sent as <c>Authorization: Bearer</c>.</summary>
    public required string Token { get; init; }

    /// <summary>Gets how long connecting and the first message may take together.</summary>
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the largest signal message accepted; a larger one closes the connection.</summary>
    public int MaxMessageBytes { get; init; } = 1 << 20;

    /// <summary>Gets how many decoded messages wait for the room's event loop before the reader stops reading the socket.</summary>
    public int ReceiveCapacity { get; init; } = 256;

    /// <summary>Gets how long the validate request may take after a failed upgrade.</summary>
    public TimeSpan ValidateTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets how long a graceful close waits for the server's close frame.</summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets a callback that adjusts the WebSocket options (proxy, certificates), or null.</summary>
    public Action<ClientWebSocketOptions>? ConfigureWebSocket { get; init; }

    /// <summary>Gets the HTTP handler of the validate request, or null for a fresh one.</summary>
    public HttpMessageHandler? ValidateHandler { get; init; }

    /// <summary>Gets the clock behind the join timeout and the keepalive.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the logger factory, or null.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory, or null for the process-wide meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }
}

/// <summary>
/// One LiveKit signal connection over <c>/rtc/v1</c> (design T-S9 section 6.2): a <see cref="ClientWebSocket"/> carrying one
/// protobuf <c>SignalRequest</c> per binary message up and one <c>SignalResponse</c> per binary message down.
/// </summary>
/// <remarks>
/// <para>
/// <b>Connect.</b> <c>{url}/rtc/v1?join_request=…</c> with <c>Authorization: Bearer</c>; a failed upgrade is explained by
/// <c>GET {url}/rtc/v1/validate</c> with the same query and header, and becomes a <see cref="LiveKitJoinException"/>. The
/// first message must be a join response (or, for a resume, a reconnect response, before which anything else is dropped); a
/// leave request first is a refused join, and the exception carries the server's requested action.
/// </para>
/// <para>
/// <b>Read.</b> One reader decodes binary messages into <see cref="Responses"/>, an ordered bounded channel: when the room's
/// event loop falls behind, the reader stops reading the socket. A text frame, a message above
/// <see cref="LiveKitSignalOptions.MaxMessageBytes"/>, or an undecodable message closes the connection. Pongs are consumed
/// here and feed the round-trip time.
/// </para>
/// <para>
/// <b>Write.</b> One writer serializes requests. <b>Keepalive:</b> <c>ping_req</c> every <c>ping_interval</c> of the join
/// response with the last round-trip time; no pong within <c>ping_timeout</c> closes the connection.
/// </para>
/// </remarks>
internal sealed class LiveKitSignalClient : IAsyncDisposable
{
    private const int InitialReceiveBytes = 16 * 1024;
    private const int MaxReasonBytes = 4096;

    private readonly ClientWebSocket socket;
    private readonly LiveKitSignalOptions options;
    private readonly ILogger logger;
    private readonly LiveKitMetrics metrics;
    private readonly Channel<SignalResponse> responses;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly ArrayBufferWriter<byte> writeBuffer = new(1024);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource<LiveKitSignalClosure> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task reader = Task.CompletedTask;
    private Task keepalive = Task.CompletedTask;
    private LiveKitSignalClosure? closure;
    private long lastPongTimestamp;
    private long lastRoundTripMilliseconds;
    private int disposed;

    private LiveKitSignalClient(ClientWebSocket socket, LiveKitSignalOptions options, ILogger logger, string endpoint)
    {
        this.socket = socket;
        this.options = options;
        this.logger = logger;
        Endpoint = endpoint;
        metrics = LiveKitMetrics.Get(options.MeterFactory);
        responses = Channel.CreateBounded<SignalResponse>(new BoundedChannelOptions(options.ReceiveCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });
    }

    /// <summary>Gets the signal endpoint, without its query.</summary>
    public string Endpoint { get; }

    /// <summary>Gets the first message: the join response, or the reconnect response of a resume.</summary>
    public SignalResponse FirstResponse { get; private set; } = null!;

    /// <summary>Gets the messages after the first, in order. The channel completes when the connection closes; <see cref="Closure"/> then says why.</summary>
    public ChannelReader<SignalResponse> Responses => responses.Reader;

    /// <summary>Gets how the connection ended, or null while it is open.</summary>
    public LiveKitSignalClosure? Closure => Volatile.Read(ref closure);

    /// <summary>Gets a task that completes with the closure once the connection closed.</summary>
    public Task<LiveKitSignalClosure> Completion => closed.Task;

    /// <summary>Gets the latest round-trip time measured by the keepalive, or null before the first pong.</summary>
    public TimeSpan? RoundTripTime => Interlocked.Read(ref lastRoundTripMilliseconds) is var ms and > 0 ? TimeSpan.FromMilliseconds(ms) : null;

    /// <summary>Builds the WebSocket URL of <c>/rtc/v1</c> with its <c>join_request</c>.</summary>
    public static Uri CreateSignalUri(Uri url, string joinRequest) => Build(url, websocket: true, "rtc/v1", joinRequest);

    /// <summary>Builds the HTTP URL of <c>/rtc/v1/validate</c> with its <c>join_request</c>.</summary>
    public static Uri CreateValidateUri(Uri url, string joinRequest) => Build(url, websocket: false, "rtc/v1/validate", joinRequest);

    /// <summary>
    /// Connects, sends the join request, and waits for the first message: a join response (or a reconnect response when
    /// <paramref name="request"/> resumes). The keepalive starts from the join response's intervals.
    /// </summary>
    /// <exception cref="LiveKitJoinException">The join failed; the exception says why.</exception>
    public static async Task<LiveKitSignalClient> ConnectAsync(LiveKitSignalOptions options, JoinRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);
        ILogger logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(LiveKitLog.SignalCategory);
        string joinRequest = LiveKitJoinRequestEncoding.Encode(request);
        Uri signalUri = CreateSignalUri(options.Url, joinRequest);
        string endpoint = signalUri.GetLeftPart(UriPartial.Path);
        int encodedBytes = request.CalculateSize();
        LiveKitLog.SignalConnecting(logger, endpoint, encodedBytes, encodedBytes > LiveKitJoinRequestEncoding.CompressionThreshold);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + options.Token);
        socket.Options.CollectHttpResponseDetails = true;
        options.ConfigureWebSocket?.Invoke(socket.Options);
        var client = new LiveKitSignalClient(socket, options, logger, endpoint);
        using var timeout = new CancellationTokenSource(options.JoinTimeout, options.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            try
            {
                await socket.ConnectAsync(signalUri, linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or HttpRequestException or IOException ||
                (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                int? upgradeStatus = socket.HttpStatusCode == 0 ? null : (int)socket.HttpStatusCode;
                LiveKitJoinException failure = timeout.IsCancellationRequested
                    ? new LiveKitJoinException(LiveKitJoinFailure.Unreachable, $"The server did not accept the signal connection within {options.JoinTimeout.TotalSeconds:0.#} s.", upgradeStatus, exception)
                    : await DiagnoseAsync(options, joinRequest, upgradeStatus, exception, cancellationToken).ConfigureAwait(false);
                LiveKitLog.JoinFailed(logger, endpoint, failure.Failure, failure.StatusCode, failure.Message);
                throw failure;
            }

            LiveKitLog.SignalConnected(logger, endpoint);
            client.reader = client.ReadLoopAsync();
            client.FirstResponse = await client.ReadFirstAsync(request.Reconnect, linked.Token, timeout, cancellationToken).ConfigureAwait(false);
            if (client.FirstResponse.Join is { } join)
            {
                client.StartKeepalive(join.PingInterval, join.PingTimeout);
            }

            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Starts (or restarts) the keepalive with the server's intervals, in seconds; zero or less turns it off.</summary>
    public void StartKeepalive(int intervalSeconds, int timeoutSeconds)
    {
        if (intervalSeconds <= 0 || timeoutSeconds <= 0 || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        LiveKitLog.KeepaliveStarted(logger, intervalSeconds, timeoutSeconds);
        Interlocked.Exchange(ref lastPongTimestamp, options.TimeProvider.GetTimestamp());
        keepalive = KeepaliveAsync(TimeSpan.FromSeconds(intervalSeconds), TimeSpan.FromSeconds(timeoutSeconds));
    }

    /// <summary>Sends one request. Requests are written one at a time, in call order.</summary>
    /// <returns>False when the connection is closed (the request is not sent).</returns>
    public async ValueTask<bool> SendAsync(SignalRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Closure is not null)
        {
            return false;
        }

        try
        {
            await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            if (Closure is not null || socket.State != WebSocketState.Open)
            {
                return false;
            }

            writeBuffer.ResetWrittenCount();
            request.WriteTo(writeBuffer);
            await socket.SendAsync(writeBuffer.WrittenMemory, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException)
        {
            LiveKitLog.SignalWriteFailed(logger, request.MessageCase.ToString(), exception);
            Close(LiveKitSignalCloseReason.TransportError, exception.Message);
            return false;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The connection was aborted while the request was being written (it closed, or the transport failed): the
            // request is not sent, as for any other closed connection.
            LiveKitLog.SignalWriteFailed(logger, request.MessageCase.ToString(), exception);
            Close(LiveKitSignalCloseReason.TransportError, exception.Message);
            return false;
        }
        finally
        {
            try
            {
                writeGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Closes the connection with a close handshake (bounded by <see cref="LiveKitSignalOptions.CloseTimeout"/>).</summary>
    public async Task CloseAsync()
    {
        if (Closure is null && socket.State == WebSocketState.Open)
        {
            using var timeout = new CancellationTokenSource(options.CloseTimeout, options.TimeProvider);
            try
            {
                await writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    TrySetClosure(new LiveKitSignalClosure(LiveKitSignalCloseReason.ClientClosed, "The client closed the connection."));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }

                await reader.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
            {
            }
        }

        Close(LiveKitSignalCloseReason.ClientClosed, "The client closed the connection.");
        await reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Closes the connection at once (no close handshake), recording why unless a reason is already recorded.</summary>
    public void Close(LiveKitSignalCloseReason reason, string detail)
    {
        TrySetClosure(new LiveKitSignalClosure(reason, detail));
        try
        {
            lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        socket.Abort();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Close(LiveKitSignalCloseReason.ClientClosed, "The client closed the connection.");
        await reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await keepalive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        responses.Writer.TryComplete();
        socket.Dispose();
        lifetime.Dispose();
        writeGate.Dispose();
    }

    private async Task<SignalResponse> ReadFirstAsync(bool resuming, CancellationToken token, CancellationTokenSource timeout, CancellationToken caller)
    {
        while (true)
        {
            SignalResponse first;
            try
            {
                if (!await responses.Reader.WaitToReadAsync(token).ConfigureAwait(false) || !responses.Reader.TryRead(out first!))
                {
                    LiveKitSignalClosure ended = Closure ?? new LiveKitSignalClosure(LiveKitSignalCloseReason.TransportError, "The connection closed.");
                    throw Fail(LiveKitJoinFailure.Refused, $"The signal connection closed before the {(resuming ? "reconnect" : "join")} response ({ended.Reason}): {ended.Detail}");
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !caller.IsCancellationRequested)
            {
                throw Fail(LiveKitJoinFailure.Unreachable, $"The server sent no {(resuming ? "reconnect" : "join")} response within {options.JoinTimeout.TotalSeconds:0.#} s.");
            }

            switch (first.MessageCase)
            {
                case SignalResponse.MessageOneofCase.Join when !resuming:
                case SignalResponse.MessageOneofCase.Reconnect when resuming:
                    return first;
                case SignalResponse.MessageOneofCase.Leave:
                    LeaveRequest leave = first.Leave!;
                    var action = (LiveKitLeaveAction)leave.Action;
                    var reason = (LiveKitDisconnectReason)leave.Reason;
                    LiveKitJoinException refused = Fail(LiveKitJoinFailure.Refused,
                        $"The server answered the {(resuming ? "resume" : "join")} with a leave request (reason {reason}, action {action}).");
                    refused.LeaveAction = action;
                    refused.LeaveReason = reason;
                    throw refused;
                case not SignalResponse.MessageOneofCase.Reconnect when resuming:
                    // A resume continues a session the server may still be talking to: anything before the reconnect
                    // response belongs to the old connection and is dropped, so the session is not declared resumed early.
                    LiveKitLog.DroppedBeforeReconnect(logger, first.MessageCase.ToString());
                    continue;
                default:
                    throw Fail(LiveKitJoinFailure.Refused, $"The server's first message is {first.MessageCase}, not a {(resuming ? "reconnect" : "join")} response.");
            }
        }
    }

    private LiveKitJoinException Fail(LiveKitJoinFailure failure, string message)
    {
        LiveKitLog.JoinFailed(logger, Endpoint, failure, null, message);
        return new LiveKitJoinException(failure, message);
    }

    private async Task ReadLoopAsync()
    {
        await Task.Yield();
        CancellationToken token = lifetime.Token;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(InitialReceiveBytes, options.MaxMessageBytes));
        int length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length >= options.MaxMessageBytes)
                    {
                        ProtocolFailure(LiveKitSignalCloseReason.MessageTooLarge, WebSocketCloseStatus.MessageTooBig,
                            $"A signal message is larger than {options.MaxMessageBytes} bytes.");
                        return;
                    }

                    byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)buffer.Length * 2, options.MaxMessageBytes));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                int room = Math.Min(buffer.Length, options.MaxMessageBytes) - length;
                if (room <= 0)
                {
                    ProtocolFailure(LiveKitSignalCloseReason.MessageTooLarge, WebSocketCloseStatus.MessageTooBig,
                        $"A signal message is larger than {options.MaxMessageBytes} bytes.");
                    return;
                }

                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(length, room), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    string description = socket.CloseStatusDescription is { Length: > 0 } text ? $" ({text})" : "";
                    TrySetClosure(new LiveKitSignalClosure(LiveKitSignalCloseReason.ServerClosed, $"The server closed the connection: {socket.CloseStatus}{description}."));
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    ProtocolFailure(LiveKitSignalCloseReason.TextFrame, WebSocketCloseStatus.InvalidMessageType,
                        "The server sent a text frame; this client speaks binary protobuf only.");
                    return;
                }

                length += result.Count;
                if (!result.EndOfMessage)
                {
                    continue;
                }

                SignalResponse message;
                try
                {
                    message = SignalResponse.Parse(buffer.AsSpan(0, length));
                }
                catch (ProtoFormatException exception)
                {
                    ProtocolFailure(LiveKitSignalCloseReason.MalformedMessage, WebSocketCloseStatus.InvalidPayloadData,
                        $"A signal message is not a valid SignalResponse: {exception.Message}");
                    return;
                }

                length = 0;
                if (message.MessageCase is SignalResponse.MessageOneofCase.PongResp or SignalResponse.MessageOneofCase.Pong)
                {
                    OnPong(message);
                    continue;
                }

                await responses.Writer.WriteAsync(message, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or ObjectDisposedException)
        {
            TrySetClosure(new LiveKitSignalClosure(LiveKitSignalCloseReason.TransportError, exception.Message));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            LiveKitSignalClosure ended = Closure ?? new LiveKitSignalClosure(LiveKitSignalCloseReason.TransportError, "The connection closed.");
            TrySetClosure(ended);
            lifetime.Cancel();
            responses.Writer.TryComplete();
            if (ended.IsProtocolError)
            {
                LiveKitLog.SignalProtocolError(logger, ended.Reason, ended.Detail);
            }
            else
            {
                LiveKitLog.SignalClosed(logger, ended.Reason, ended.Detail);
            }
        }
    }

    private void ProtocolFailure(LiveKitSignalCloseReason reason, WebSocketCloseStatus status, string detail)
    {
        TrySetClosure(new LiveKitSignalClosure(reason, detail));
        try
        {
            // Tell the server why, without waiting: the connection is abandoned either way.
            _ = socket.CloseOutputAsync(status, "", CancellationToken.None).ContinueWith(
                static (task, state) => ((ClientWebSocket)state!).Abort(), socket, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            socket.Abort();
        }
    }

    private void OnPong(SignalResponse message)
    {
        long now = options.TimeProvider.GetTimestamp();
        Interlocked.Exchange(ref lastPongTimestamp, now);
        long sent = message.PongResp?.LastPingTimestamp ?? message.Pong ?? 0;
        if (sent <= 0)
        {
            return;
        }

        long roundTrip = options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds() - sent;
        if (roundTrip >= 0)
        {
            Interlocked.Exchange(ref lastRoundTripMilliseconds, Math.Max(1, roundTrip));
            metrics.SignalRoundTrip.Record(roundTrip);
        }
    }

    private async Task KeepaliveAsync(TimeSpan interval, TimeSpan timeout)
    {
        CancellationToken token = lifetime.Token;
        TimeProvider time = options.TimeProvider;
        long nextPing = time.GetTimestamp() + ToTicks(interval, time);
        try
        {
            while (!token.IsCancellationRequested)
            {
                long now = time.GetTimestamp();
                long deadline = Interlocked.Read(ref lastPongTimestamp) + ToTicks(timeout, time);
                if (now >= deadline)
                {
                    LiveKitLog.PingTimeout(logger, (int)timeout.TotalSeconds);
                    Close(LiveKitSignalCloseReason.PingTimeout, $"No pong within {timeout.TotalSeconds:0} s.");
                    return;
                }

                if (now >= nextPing)
                {
                    nextPing = now + ToTicks(interval, time);
                    var ping = new SignalRequest
                    {
                        PingReq = new Ping
                        {
                            Timestamp = time.GetUtcNow().ToUnixTimeMilliseconds(),
                            Rtt = Interlocked.Read(ref lastRoundTripMilliseconds)
                        }
                    };
                    if (!await SendAsync(ping, token).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                long wait = Math.Min(nextPing, deadline) - now;
                await Task.Delay(TimeSpan.FromSeconds((double)wait / time.TimestampFrequency), time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static long ToTicks(TimeSpan span, TimeProvider time) => (long)(span.TotalSeconds * time.TimestampFrequency);

    private void TrySetClosure(LiveKitSignalClosure value)
    {
        if (Interlocked.CompareExchange(ref closure, value, null) is null)
        {
            closed.TrySetResult(value);
        }
    }

    private static async Task<LiveKitJoinException> DiagnoseAsync(
        LiveKitSignalOptions options,
        string joinRequest,
        int? upgradeStatus,
        Exception upgradeError,
        CancellationToken cancellationToken)
    {
        Uri validate = CreateValidateUri(options.Url, joinRequest);
        HttpMessageHandler handler = options.ValidateHandler ?? new SocketsHttpHandler();
        using var http = new HttpClient(handler, disposeHandler: options.ValidateHandler is null) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = new CancellationTokenSource(options.ValidateTimeout, options.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, validate);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            string reason = await ReadReasonAsync(response, linked.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                // The server accepts the join; the upgrade itself failed (a proxy, a transient error).
                return upgradeStatus is { } failed && failed >= 400
                    ? new LiveKitJoinException(Classify(failed), $"The signal upgrade failed with HTTP {failed}; validation succeeded.", failed, upgradeError)
                    : new LiveKitJoinException(LiveKitJoinFailure.Unreachable, $"The signal connection could not be opened: {upgradeError.Message}", upgradeStatus, upgradeError);
            }

            string detail = reason.Length > 0 ? reason : response.ReasonPhrase ?? response.StatusCode.ToString();
            return new LiveKitJoinException(Classify(status), $"The server refused the join (HTTP {status}): {detail}", status, upgradeError);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new LiveKitJoinException(LiveKitJoinFailure.Unreachable, $"The server could not be reached: {upgradeError.Message}", upgradeStatus, upgradeError);
        }
    }

    /// <summary>Maps an HTTP status of the signal endpoint or its validate request to a join failure.</summary>
    public static LiveKitJoinFailure Classify(int status) => status switch
    {
        (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden => LiveKitJoinFailure.Unauthorized,
        (int)HttpStatusCode.NotFound => LiveKitJoinFailure.RoomNotFound,
        (int)HttpStatusCode.TooManyRequests or (int)HttpStatusCode.ServiceUnavailable => LiveKitJoinFailure.ServerLimit,
        (int)HttpStatusCode.BadGateway or (int)HttpStatusCode.GatewayTimeout => LiveKitJoinFailure.Unreachable,
        _ => LiveKitJoinFailure.Refused
    };

    private static async Task<string> ReadReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[MaxReasonBytes];
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await body.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        return Encoding.UTF8.GetString(buffer, 0, read).Trim();
    }

    private static Uri Build(Uri url, bool websocket, string path, string joinRequest)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
        {
            throw new ArgumentException("The LiveKit URL must be absolute.", nameof(url));
        }

        string scheme = url.Scheme.ToLowerInvariant() switch
        {
            "wss" or "https" => websocket ? "wss" : "https",
            "ws" or "http" => websocket ? "ws" : "http",
            _ => throw new ArgumentException($"The LiveKit URL scheme must be wss, ws, https or http, not '{url.Scheme}'.", nameof(url))
        };

        var builder = new UriBuilder(url)
        {
            Scheme = scheme,
            Port = url.IsDefaultPort ? -1 : url.Port,
            Path = (url.AbsolutePath.EndsWith('/') ? url.AbsolutePath : url.AbsolutePath + "/") + path,
            Query = "join_request=" + Uri.EscapeDataString(joinRequest),
            Fragment = ""
        };
        return builder.Uri;
    }
}
