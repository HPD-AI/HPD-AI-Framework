#nullable enable

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace HPD.Media.Sip;

/// <summary>
/// What a <see cref="SipStreamConnection"/> reports to the component that owns it (the connection manager, or a test
/// transport). Calls come from the connection's receive loop or timer and must not block.
/// </summary>
internal interface ISipConnectionOwner
{
    /// <summary>A complete framed message; valid only during the call.</summary>
    void OnMessage(SipStreamConnection connection, ReadOnlySpan<byte> message);

    /// <summary>A framing error with the head bytes; see <see cref="ISipTransportSink.OnFramingError"/>.</summary>
    void OnFramingError(SipStreamConnection connection, SipFramingError error, ReadOnlySpan<byte> head);

    /// <summary>The connection closed; called once, before queued writes finish draining.</summary>
    void OnClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error);

    /// <summary>A CRLF keep-alive was sent or received (statistics).</summary>
    void OnKeepAliveTraffic(SipStreamConnection connection, SipKeepAliveTraffic traffic);
}

/// <summary>
/// CRLF keep-alive traffic on a stream connection (RFC 5626 section 4.4.1).
/// </summary>
internal enum SipKeepAliveTraffic
{
    /// <summary>We sent a CRLFCRLF ping.</summary>
    PingSent = 0,

    /// <summary>The peer sent a ping; we answered with a CRLF pong.</summary>
    PingReceived = 1,

    /// <summary>The peer sent a CRLF pong.</summary>
    PongReceived = 2
}

/// <summary>
/// One TCP or TLS connection carrying SIP (RFC 3261 section 18.3): a receive loop that frames messages
/// (<see cref="SipStreamFramer"/>), a bounded write queue drained by one writer, CRLF keep-alives (RFC 5626 section
/// 4.4.1), pinning, and the idle, first-message, and slow-sender timeouts.
/// </summary>
/// <remarks>
/// <para>
/// Sends copy the bytes into a pooled buffer and queue them; they never wait for the network. A peer that does not read
/// until <see cref="SipTransportOptions.MaxConnectionWriteQueueBytes"/> are queued is disconnected rather than allowed to
/// grow memory.
/// </para>
/// <para>
/// Pins (transactions, dialogs, registrations) keep a connection open past its idle timeout; a pinned connection sends a
/// CRLFCRLF ping after <see cref="SipTransportOptions.StreamKeepAliveInterval"/> of send idleness and fails when no pong
/// (or any other data) arrives within <see cref="SipTransportOptions.StreamKeepAliveTimeout"/>
/// (<c>re/sip/transp.c:315-337</c>; <c>pj/sip_transport_tcp.c:1708-1745</c>). Keep-alive flows (RFC 5626 outbound) set
/// their own interval with 80-100 % jitter (RFC 5626 section 4.4.1; <c>re/sip/keepalive.c:53-56</c>). Received pings are
/// always answered with one CRLF.
/// </para>
/// <para>
/// One timer serves every deadline. Activity only stores timestamps; the timer re-arms itself to the earliest deadline when
/// it fires, so the hot path never touches it.
/// </para>
/// </remarks>
internal sealed class SipStreamConnection
{
    private static readonly byte[] PingBytes = "\r\n\r\n"u8.ToArray();
    private static readonly byte[] PongBytes = "\r\n"u8.ToArray();
    private const long NoTimestamp = long.MinValue;
    private static long nextId;

    private readonly ISipConnectionOwner owner;
    private readonly SipTransportOptions options;
    private readonly TimeProvider time;
    private readonly Socket? socket;
    private readonly Stream stream;
    private readonly SipStreamFramer framer;
    private readonly Channel<WriteItem> writes;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private readonly List<SipKeepAlive> keepAlives = [];
    private readonly ConcurrentDictionary<string, bool> verifiedIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly long createdTimestamp;
    private ITimer? timer;
    private Task receiveLoop = Task.CompletedTask;
    private Task writeLoop = Task.CompletedTask;
    private Task? closeTask;
    private long queuedBytes;
    private long lastActivityTimestamp;
    private long lastSendTimestamp;
    private long partialSinceTimestamp = NoTimestamp;
    private long pongDeadlineTimestamp = NoTimestamp;
    private TimeSpan nextKeepAliveDelay;
    private int pins;
    private int state;   // 0 open, 1 closing, 2 closed
    private bool firstMessageSeen;
    private bool started;
    private SipConnectionCloseReason closeReason;

    /// <summary>Creates a connection over an established (and, for TLS, authenticated) stream; call <see cref="Start"/> next.</summary>
    /// <param name="owner">Receives messages and the close notification.</param>
    /// <param name="options">Limits and timeouts.</param>
    /// <param name="protocol">TCP or TLS.</param>
    /// <param name="listener">The listener the connection was accepted on or advertises (Via, Contact).</param>
    /// <param name="stream">The byte stream; owned by the connection.</param>
    /// <param name="socket">The socket under the stream, or null (tests); owned by the connection.</param>
    /// <param name="localEndPoint">The local endpoint.</param>
    /// <param name="remoteEndPoint">The remote endpoint.</param>
    /// <param name="isInbound">True when accepted, false when opened by us.</param>
    /// <param name="tlsHost">For TLS connections we opened, the server name validated; otherwise null.</param>
    /// <param name="remoteCertificate">The peer's TLS certificate, or null.</param>
    public SipStreamConnection(
        ISipConnectionOwner owner,
        SipTransportOptions options,
        SipTransportProtocol protocol,
        SipListener listener,
        Stream stream,
        Socket? socket,
        IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint,
        bool isInbound,
        string? tlsHost = null,
        X509Certificate2? remoteCertificate = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentNullException.ThrowIfNull(stream);
        if (protocol == SipTransportProtocol.Udp)
        {
            throw new ArgumentException("A stream connection is TCP or TLS.", nameof(protocol));
        }

        this.owner = owner;
        this.options = options;
        time = options.TimeProvider;
        this.stream = stream;
        this.socket = socket;
        Protocol = protocol;
        Listener = listener;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        IsInbound = isInbound;
        TlsHost = tlsHost;
        RemoteCertificate = remoteCertificate;
        Id = $"{(protocol == SipTransportProtocol.Tls ? "tls" : "tcp")}-{Interlocked.Increment(ref nextId)}";
        Source = new SipTransportSource(protocol, listener, localEndPoint, remoteEndPoint, this);
        framer = new SipStreamFramer(options.MaxMessageBytes, options.MaxConnectionReceiveBytes);
        writes = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        createdTimestamp = time.GetTimestamp();
        lastActivityTimestamp = createdTimestamp;
        lastSendTimestamp = createdTimestamp;
    }

    /// <summary>Gets the connection identifier (<c>tcp-N</c>, <c>tls-N</c>), unique in the process.</summary>
    public string Id { get; }

    /// <summary>Gets the transport: TCP or TLS.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the listener the connection belongs to.</summary>
    public SipListener Listener { get; }

    /// <summary>Gets the local endpoint.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets the remote endpoint.</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets a value indicating whether the peer opened the connection.</summary>
    public bool IsInbound { get; }

    /// <summary>Gets the TLS server name validated for a connection we opened, or null.</summary>
    public string? TlsHost { get; }

    /// <summary>Gets the peer's TLS certificate (server certificate, or client certificate under mutual TLS), or null.</summary>
    public X509Certificate2? RemoteCertificate { get; }

    /// <summary>Gets the source descriptor handed up with every message of this connection.</summary>
    public SipTransportSource Source { get; }

    /// <summary>Gets a value indicating whether the connection accepts sends.</summary>
    public bool IsOpen => Volatile.Read(ref state) == 0;

    /// <summary>Gets why the connection closed, once it has.</summary>
    public SipConnectionCloseReason? CloseReason => Volatile.Read(ref state) == 0 ? null : closeReason;

    /// <summary>Gets the number of pins.</summary>
    public int Pins => Volatile.Read(ref pins);

    /// <summary>Gets the bytes queued for sending.</summary>
    public long QueuedBytes => Interlocked.Read(ref queuedBytes);

    /// <summary>Gets a task that completes when the connection has fully closed.</summary>
    public Task Completion => closeTask ?? Task.CompletedTask;

    internal object? ManagerState { get; set; }

    /// <summary>Starts the receive and write loops and the timer.</summary>
    public void Start()
    {
        lock (gate)
        {
            if (started)
            {
                throw new InvalidOperationException("The connection has already started.");
            }

            started = true;
            timer = time.CreateTimer(static s => ((SipStreamConnection)s!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        writeLoop = WriteLoopAsync();
        receiveLoop = ReceiveLoopAsync();
        lock (gate)
        {
            if (state == 0)
            {
                ArmTimerLocked(time.GetTimestamp());
            }
        }
    }

    /// <summary>
    /// Queues <paramref name="data"/> for sending. Never waits for the network.
    /// </summary>
    /// <exception cref="SipTransportException">The connection is closed, or the write queue limit was reached (the connection then closes).</exception>
    public void Send(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref state) != 0)
        {
            throw new SipTransportException(Diagnostics.SipTransportError.ConnectionLost, $"Connection {Id} to {RemoteEndPoint} is closed.");
        }

        if (data.IsEmpty)
        {
            return;
        }

        long queued = Interlocked.Add(ref queuedBytes, data.Length);
        if (queued > options.MaxConnectionWriteQueueBytes)
        {
            Interlocked.Add(ref queuedBytes, -data.Length);
            BeginClose(SipConnectionCloseReason.WriteQueueFull, null, drain: false);
            throw new SipTransportException(
                Diagnostics.SipTransportError.WriteQueueFull,
                $"Connection {Id} to {RemoteEndPoint} has {queued - data.Length} bytes queued; the peer is not reading.");
        }

        byte[] copy = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(copy);
        if (!writes.Writer.TryWrite(new WriteItem(copy, data.Length)))
        {
            Interlocked.Add(ref queuedBytes, -data.Length);
            ArrayPool<byte>.Shared.Return(copy);
            throw new SipTransportException(Diagnostics.SipTransportError.ConnectionLost, $"Connection {Id} to {RemoteEndPoint} is closed.");
        }

        long now = time.GetTimestamp();
        Volatile.Write(ref lastSendTimestamp, now);
        Volatile.Write(ref lastActivityTimestamp, now);
    }

    /// <summary>Queues <paramref name="data"/>; the returned task is already complete or faulted with a <see cref="SipTransportException"/>.</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            Send(data.Span);
            return ValueTask.CompletedTask;
        }
        catch (SipTransportException exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    /// <summary>Adds a pin: the connection stays open while pinned and sends keep-alives.</summary>
    public void AddPin()
    {
        lock (gate)
        {
            pins++;
            if (pins == 1)
            {
                nextKeepAliveDelay = KeepAliveIntervalLocked();
                ArmTimerLocked(time.GetTimestamp());
            }
        }
    }

    /// <summary>Removes a pin added by <see cref="AddPin"/>.</summary>
    public void ReleasePin()
    {
        lock (gate)
        {
            if (pins == 0)
            {
                throw new InvalidOperationException("The connection is not pinned.");
            }

            pins--;
            if (pins == 0)
            {
                // The idle period starts when the last user lets go.
                Volatile.Write(ref lastActivityTimestamp, time.GetTimestamp());
                ArmTimerLocked(time.GetTimestamp());
            }
        }
    }

    /// <summary>Starts closing: no more sends; queued writes drain (bounded by the drain timeout) when <paramref name="drain"/>.</summary>
    public Task CloseAsync(bool drain = true) => BeginClose(SipConnectionCloseReason.Local, null, drain);

    /// <summary>Returns true when the peer's certificate identifies <paramref name="host"/> (cached per host).</summary>
    internal bool CertificateIdentifies(string host, bool strict)
    {
        X509Certificate2? certificate = RemoteCertificate;
        if (certificate is null)
        {
            return false;
        }

        if (TlsHost is not null && string.Equals(TlsHost, host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string key = strict ? "!" + host : host;
        return verifiedIdentities.GetOrAdd(key, static (_, state) => SipTlsIdentity.Matches(state.certificate, state.host, state.strict), (certificate, host, strict));
    }

    internal void AddKeepAlive(SipKeepAlive keepAlive)
    {
        bool closed;
        lock (gate)
        {
            closed = state != 0;
            if (!closed)
            {
                keepAlives.Add(keepAlive);
                pins++;
                nextKeepAliveDelay = KeepAliveIntervalLocked();
                ArmTimerLocked(time.GetTimestamp());
            }
        }

        if (closed)
        {
            keepAlive.OnConnectionClosed(closeReason);
        }
    }

    internal void RemoveKeepAlive(SipKeepAlive keepAlive)
    {
        lock (gate)
        {
            if (keepAlives.Remove(keepAlive) && pins > 0)
            {
                pins--;
                nextKeepAliveDelay = KeepAliveIntervalLocked();
                if (pins == 0)
                {
                    Volatile.Write(ref lastActivityTimestamp, time.GetTimestamp());
                }

                ArmTimerLocked(time.GetTimestamp());
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        await Task.Yield();
        SipConnectionCloseReason reason = SipConnectionCloseReason.RemoteClosed;
        Exception? failure = null;
        CancellationToken token = lifetime.Token;
        try
        {
            while (Volatile.Read(ref state) == 0)
            {
                Memory<byte> free = framer.GetReadBuffer();
                if (free.IsEmpty)
                {
                    reason = SipConnectionCloseReason.ReceiveLimit;
                    break;
                }

                int read = await stream.ReadAsync(free, token).ConfigureAwait(false);
                if (read == 0)
                {
                    reason = SipConnectionCloseReason.RemoteClosed;
                    break;
                }

                framer.Advance(read);
                long now = time.GetTimestamp();
                Volatile.Write(ref lastActivityTimestamp, now);
                Volatile.Write(ref pongDeadlineTimestamp, NoTimestamp);
                if (!ProcessFrames(now, out reason))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            reason = SipConnectionCloseReason.Local;
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            reason = Volatile.Read(ref state) == 0 ? SipConnectionCloseReason.Error : closeReason;
            failure = Volatile.Read(ref state) == 0 ? exception : null;
        }
        finally
        {
            _ = BeginClose(reason, failure, drain: reason is SipConnectionCloseReason.FramingError or SipConnectionCloseReason.RemoteClosed);
            framer.Dispose();
        }
    }

    // Returns false when the connection must close.
    private bool ProcessFrames(long now, out SipConnectionCloseReason reason)
    {
        reason = SipConnectionCloseReason.RemoteClosed;
        bool completedMessage = false;
        while (true)
        {
            SipStreamFrameKind kind = framer.ReadFrame(out ReadOnlySpan<byte> frame);
            switch (kind)
            {
                case SipStreamFrameKind.NeedMoreData:
                    UpdatePartial(now, completedMessage);
                    return true;

                case SipStreamFrameKind.Message:
                    completedMessage = true;
                    firstMessageSeen = true;
                    owner.OnMessage(this, frame);
                    break;

                case SipStreamFrameKind.Ping:
                    owner.OnKeepAliveTraffic(this, SipKeepAliveTraffic.PingReceived);
                    try
                    {
                        Send(PongBytes);
                    }
                    catch (SipTransportException)
                    {
                        reason = closeReason;
                        return false;
                    }

                    break;

                case SipStreamFrameKind.Pong:
                    owner.OnKeepAliveTraffic(this, SipKeepAliveTraffic.PongReceived);
                    break;

                case SipStreamFrameKind.Error:
                    SipFramingError error = framer.Error;
                    owner.OnFramingError(this, error, frame);
                    if (error != SipFramingError.BodyTooLarge)
                    {
                        reason = SipConnectionCloseReason.FramingError;
                        return false;
                    }

                    completedMessage = true;
                    break;
            }

            if (Volatile.Read(ref state) != 0)
            {
                reason = closeReason;
                return false;
            }
        }
    }

    private void UpdatePartial(long now, bool completedMessage)
    {
        if (!framer.HasPartialMessage)
        {
            Volatile.Write(ref partialSinceTimestamp, NoTimestamp);
        }
        else if (completedMessage || Volatile.Read(ref partialSinceTimestamp) == NoTimestamp)
        {
            Volatile.Write(ref partialSinceTimestamp, now);
        }
    }

    private async Task WriteLoopAsync()
    {
        await Task.Yield();
        ChannelReader<WriteItem> reader = writes.Reader;
        CancellationToken token = lifetime.Token;
        try
        {
            while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (reader.TryRead(out WriteItem item))
                {
                    try
                    {
                        await stream.WriteAsync(item.Buffer.AsMemory(0, item.Length), token).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Add(ref queuedBytes, -item.Length);
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _ = BeginClose(SipConnectionCloseReason.Error, exception, drain: false);
        }
        finally
        {
            while (reader.TryRead(out WriteItem item))
            {
                Interlocked.Add(ref queuedBytes, -item.Length);
                ArrayPool<byte>.Shared.Return(item.Buffer);
            }
        }
    }

    private void OnTimer()
    {
        SipConnectionCloseReason? close = null;
        bool ping = false;
        lock (gate)
        {
            if (state != 0)
            {
                return;
            }

            long now = time.GetTimestamp();
            if (IsInbound && !firstMessageSeen && Elapsed(createdTimestamp, now) >= options.FirstMessageTimeout)
            {
                close = SipConnectionCloseReason.SlowSender;
            }
            else if (Volatile.Read(ref partialSinceTimestamp) is var partial and not NoTimestamp && Elapsed(partial, now) >= options.MessageCompletionTimeout)
            {
                close = SipConnectionCloseReason.SlowSender;
            }
            else if (Volatile.Read(ref pongDeadlineTimestamp) is var pong and not NoTimestamp && now >= pong)
            {
                close = SipConnectionCloseReason.KeepAliveTimeout;
            }
            else if (pins == 0 && Elapsed(Volatile.Read(ref lastActivityTimestamp), now) >= IdleTimeout)
            {
                close = SipConnectionCloseReason.Idle;
            }
            else if (pins > 0 && Volatile.Read(ref pongDeadlineTimestamp) == NoTimestamp &&
                     Elapsed(Volatile.Read(ref lastSendTimestamp), now) >= nextKeepAliveDelay)
            {
                ping = true;
            }

            if (close is null && !ping)
            {
                ArmTimerLocked(now);
            }
        }

        if (close is { } reason)
        {
            _ = BeginClose(reason, null, drain: reason is SipConnectionCloseReason.Idle);
            return;
        }

        if (ping)
        {
            SendPing();
        }
    }

    private void SendPing()
    {
        long now = time.GetTimestamp();
        try
        {
            Send(PingBytes);
        }
        catch (SipTransportException)
        {
            return;
        }

        lock (gate)
        {
            Volatile.Write(ref pongDeadlineTimestamp, now + ToTimestampTicks(options.StreamKeepAliveTimeout));
            nextKeepAliveDelay = KeepAliveIntervalLocked();
            ArmTimerLocked(now);
        }

        owner.OnKeepAliveTraffic(this, SipKeepAliveTraffic.PingSent);
    }

    private void ArmTimerLocked(long now)
    {
        if (timer is null || state != 0)
        {
            return;
        }

        TimeSpan due = TimeSpan.MaxValue;
        if (IsInbound && !firstMessageSeen)
        {
            due = Min(due, options.FirstMessageTimeout - Elapsed(createdTimestamp, now));
        }

        if (Volatile.Read(ref partialSinceTimestamp) is var partial and not NoTimestamp)
        {
            due = Min(due, options.MessageCompletionTimeout - Elapsed(partial, now));
        }

        if (Volatile.Read(ref pongDeadlineTimestamp) is var pong and not NoTimestamp)
        {
            due = Min(due, Elapsed(now, pong));
        }

        if (pins == 0)
        {
            due = Min(due, IdleTimeout - Elapsed(Volatile.Read(ref lastActivityTimestamp), now));
        }
        else if (Volatile.Read(ref pongDeadlineTimestamp) == NoTimestamp)
        {
            due = Min(due, nextKeepAliveDelay - Elapsed(Volatile.Read(ref lastSendTimestamp), now));
        }

        // A message that starts later is checked at least once per completion timeout.
        due = Min(due, options.MessageCompletionTimeout);
        if (due < TimeSpan.Zero)
        {
            due = TimeSpan.Zero;
        }

        timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    // The shortest interval any flow asks for (pins alone use the stream keep-alive interval); RFC 5626 jitter when a
    // flow asks for it.
    private TimeSpan KeepAliveIntervalLocked()
    {
        TimeSpan interval = options.StreamKeepAliveInterval;
        bool jitter = false;
        foreach (SipKeepAlive keepAlive in keepAlives)
        {
            interval = Min(interval, keepAlive.Options.Interval ?? options.StreamKeepAliveInterval);
            jitter |= keepAlive.Options.Jitter;
        }

        return jitter ? SipKeepAlive.Jittered(interval, options.JitterSource) : interval;
    }

    private TimeSpan IdleTimeout => IsInbound ? options.InboundIdleTimeout : options.OutboundIdleTimeout;

    private Task BeginClose(SipConnectionCloseReason reason, Exception? error, bool drain)
    {
        SipKeepAlive[] flows;
        lock (gate)
        {
            if (state != 0)
            {
                return closeTask ?? Task.CompletedTask;
            }

            state = 1;
            closeReason = reason;
            flows = keepAlives.Count == 0 ? [] : keepAlives.ToArray();
            keepAlives.Clear();
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            closeTask = CloseCoreAsync(drain);
        }

        writes.Writer.TryComplete();
        try
        {
            owner.OnClosed(this, reason, error);
        }
        finally
        {
            foreach (SipKeepAlive flow in flows)
            {
                flow.OnConnectionClosed(reason);
            }
        }

        return closeTask;
    }

    private async Task CloseCoreAsync(bool drain)
    {
        await Task.Yield();
        if (drain && started)
        {
            try
            {
                await writeLoop.WaitAsync(options.DrainTimeout, time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            if (stream is SslStream ssl && writeLoop.IsCompletedSuccessfully)
            {
                try
                {
                    using var shutdown = new CancellationTokenSource(options.DrainTimeout, time);
                    await ssl.ShutdownAsync().WaitAsync(shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The close_notify is a courtesy. When the peer has closed already, the platform's TLS library fails it
                    // with an exception type of its own (OpenSSL's is internal to .NET); the close goes on either way.
                }
            }
        }

        lifetime.Cancel();
        try
        {
            socket?.Shutdown(SocketShutdown.Both);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
        }

        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
        }

        socket?.Dispose();
        timer?.Dispose();
        try
        {
            await Task.WhenAll(receiveLoop, writeLoop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }

        lifetime.Dispose();
        Volatile.Write(ref state, 2);
    }

    private TimeSpan Elapsed(long from, long to) => time.GetElapsedTime(from, to);

    private long ToTimestampTicks(TimeSpan span) => (long)(span.Ticks * ((double)time.TimestampFrequency / TimeSpan.TicksPerSecond));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private readonly record struct WriteItem(byte[] Buffer, int Length);
}
