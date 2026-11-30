#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Threading.Tasks.Sources;
using HPD.Media.Stun;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

/// <summary>
/// Classifies a TURN stream frame header.
/// </summary>
public enum TurnStreamFrameStatus
{
    /// <summary>The header names a complete STUN message or ChannelData message.</summary>
    Success = 0,

    /// <summary>Fewer than four bytes are available; read more first.</summary>
    NeedMoreData = 1,

    /// <summary>The first two bits are neither 0b00 (STUN) nor 0b01 (ChannelData); the stream is out of sync.</summary>
    InvalidFrame = 2
}

/// <summary>
/// Delimits TURN messages on a TCP or TLS stream (RFC 5766 sections 2.1 and 11.5, RFC 8656 section 12.5): a STUN
/// message is its 20-byte header plus the length in that header, and a ChannelData message is its 4-byte header plus
/// its length padded to a multiple of four.
/// </summary>
public static class TurnStreamFraming
{
    /// <summary>Gets the bytes needed to read a frame's length: the ChannelData header, also the start of a STUN header.</summary>
    public const int HeaderLength = 4;

    /// <summary>Gets the longest frame: a STUN message with the largest length a 16-bit multiple of four allows.</summary>
    public const int MaxFrameLength = StunMessage.HeaderLength + 65532;

    /// <summary>
    /// Reads the length of the frame that starts at <paramref name="header"/>, including ChannelData padding, so a reader
    /// knows how many bytes belong to it.
    /// </summary>
    public static TurnStreamFrameStatus TryGetFrameLength(ReadOnlySpan<byte> header, out int frameLength)
    {
        frameLength = 0;
        if (header.Length < HeaderLength)
        {
            return TurnStreamFrameStatus.NeedMoreData;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
        switch (header[0] & 0xC0)
        {
            case 0x00:
                // STUN message lengths are multiples of four (RFC 8489 section 5).
                if ((length & 3) != 0)
                {
                    return TurnStreamFrameStatus.InvalidFrame;
                }

                frameLength = StunMessage.HeaderLength + length;
                return TurnStreamFrameStatus.Success;
            case 0x40:
                if (!TurnChannelDataMessage.IsValidChannelNumber(BinaryPrimitives.ReadUInt16BigEndian(header)))
                {
                    return TurnStreamFrameStatus.InvalidFrame;
                }

                // Over TCP and TLS ChannelData is always padded to a multiple of four (RFC 5766 section 11.5).
                frameLength = TurnChannelDataMessage.GetEncodedLength(length);
                return TurnStreamFrameStatus.Success;
            default:
                return TurnStreamFrameStatus.InvalidFrame;
        }
    }
}

/// <summary>
/// The connection between a TURN allocation and its server: a UDP socket, or one TCP or TLS connection per allocation.
/// It carries whole TURN messages, STUN or ChannelData, in both directions; the allocation logic above it is the same
/// for every transport.
/// </summary>
internal abstract class TurnServerTransport : IAsyncDisposable
{
    protected TurnServerTransport(IPEndPoint serverEndPoint, IceServerTransport protocol)
    {
        ServerEndPoint = serverEndPoint;
        Protocol = protocol;
    }

    /// <summary>Gets the server's address and port.</summary>
    public IPEndPoint ServerEndPoint { get; }

    /// <summary>Gets the transport to the server.</summary>
    public IceServerTransport Protocol { get; }

    /// <summary>Gets a value indicating whether the transport is reliable, so requests are not retransmitted (RFC 8489 section 6.2.2).</summary>
    public bool IsReliable => Protocol != IceServerTransport.Udp;

    /// <summary>Gets the local endpoint of the socket or connection.</summary>
    public abstract IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets a task that completes when the connection to the server is lost; it never completes for UDP.</summary>
    public abstract Task Lost { get; }

    /// <summary>Gets a value indicating whether the connection to the server is lost.</summary>
    public bool IsLost => Lost.IsCompleted;

    /// <summary>Sends one STUN message or ChannelData message to the server.</summary>
    public abstract ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>
    /// Receives the next message from the server into <paramref name="destination"/> and returns its length, or 0 once the
    /// connection is lost or the transport disposed. A message longer than <paramref name="destination"/> is skipped.
    /// </summary>
    public abstract ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken);

    /// <summary>Creates a datagram path that exchanges messages with the server over this transport, without owning it.</summary>
    public virtual IDatagramPath CreatePath() => new TurnServerPath(this);

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();
}

/// <summary>TURN over UDP on a socket that the transport may share, such as an ICE agent's.</summary>
internal sealed class UdpTurnServerTransport : TurnServerTransport
{
    private static readonly Task Never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
    private readonly Socket socket;
    private readonly bool ownsSocket;

    public UdpTurnServerTransport(Socket socket, IPEndPoint serverEndPoint, bool ownsSocket)
        : base(serverEndPoint, IceServerTransport.Udp)
    {
        this.socket = socket;
        this.ownsSocket = ownsSocket;
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
    }

    public override IPEndPoint LocalEndPoint { get; }

    public override Task Lost => Never;

    public Socket Socket => socket;

    /// <summary>A UDP path on the socket, filtered to the server, which receives without allocating.</summary>
    public override IDatagramPath CreatePath() =>
        new UdpDatagramPath(socket, ServerEndPoint, new UdpDatagramPathOptions(), ownsSocket: false);

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        _ = await socket.SendToAsync(message, SocketFlags.None, ServerEndPoint, cancellationToken).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        EndPoint any = new IPEndPoint(
            ServerEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);
        while (true)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(destination, SocketFlags.None, any, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
                // ICMP port-unreachable from an earlier send surfaces as a reset on some platforms.
                continue;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }

            if (result.RemoteEndPoint is IPEndPoint source &&
                source.Port == ServerEndPoint.Port &&
                Normalize(source.Address).Equals(Normalize(ServerEndPoint.Address)))
            {
                return result.ReceivedBytes;
            }
        }
    }

    public override ValueTask DisposeAsync()
    {
        if (ownsSocket)
        {
            socket.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

/// <summary>
/// TURN over one TCP or TLS connection (RFC 5766 section 2.1; RFC 6062 is not used, so the relayed transport stays UDP).
/// A single read loop delimits the stream into messages and queues them, so any number of readers may take whole
/// messages as from a datagram socket; sends are serialized so messages never interleave.
/// </summary>
internal sealed class TurnStreamConnection : TurnServerTransport
{
    private const int QueueCapacity = 512;
    private readonly Socket socket;
    private readonly Stream stream;
    private readonly StreamFrameQueue frames = new(QueueCapacity);
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task reading;
    private int disposed;

    private TurnStreamConnection(Socket socket, Stream stream, IPEndPoint serverEndPoint, IceServerTransport protocol)
        : base(serverEndPoint, protocol)
    {
        this.socket = socket;
        this.stream = stream;
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        reading = Task.Run(ReadLoopAsync);
    }

    public override IPEndPoint LocalEndPoint { get; }

    public override Task Lost => lost.Task;

    /// <summary>Gets why the connection was lost, once it is.</summary>
    public string? LossReason { get; private set; }

    /// <summary>
    /// Connects to <paramref name="serverEndPoint"/> over TCP, and for TLS authenticates the server with
    /// <paramref name="serverName"/> as SNI and the platform's certificate validation, or <paramref name="tls"/>'s.
    /// </summary>
    /// <exception cref="SocketException">The TCP connection failed.</exception>
    /// <exception cref="AuthenticationException">The TLS handshake failed, for example on an untrusted certificate.</exception>
    public static async ValueTask<TurnStreamConnection> ConnectAsync(
        IPEndPoint serverEndPoint,
        IceServerTransport protocol,
        string serverName,
        TurnTlsOptions? tls,
        IPAddress? localAddress,
        CancellationToken cancellationToken)
    {
        if (protocol == IceServerTransport.Udp)
        {
            throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "A stream connection is TCP or TLS.");
        }

        Socket socket = await StreamSockets.ConnectTcpAsync(serverEndPoint, localAddress, cancellationToken).ConfigureAwait(false);
        Stream? stream = null;
        try
        {
            stream = new NetworkStream(socket, ownsSocket: false);
            if (protocol == IceServerTransport.Tls)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                await ssl.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = serverName,
                        RemoteCertificateValidationCallback = tls?.RemoteCertificateValidation
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            var connection = new TurnStreamConnection(socket, stream, serverEndPoint, protocol);
            stream = null;
            return connection;
        }
        catch
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            socket.Dispose();
            throw;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (IsLost)
        {
            throw new IOException("The connection to the TURN server is lost.");
        }

        // ChannelData written by anyone without padding is padded here: a stream needs it (RFC 5766 section 11.5).
        int padding = message.Length >= TurnChannelDataMessage.HeaderLength && (message.Span[0] & 0xC0) == 0x40
            ? (4 - (message.Length & 3)) & 3
            : 0;
        await sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            if (padding != 0)
            {
                await stream.WriteAsync(Padding.AsMemory(0, padding), cancellationToken).ConfigureAwait(false);
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            MarkLost("Sending to the TURN server failed: " + ex.Message);
            throw new IOException("The connection to the TURN server is lost.", ex);
        }
        finally
        {
            sendGate.Release();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (frames.TryRead(out StreamFrameQueue.Frame frame))
            {
                try
                {
                    if (frame.Length <= destination.Length)
                    {
                        frame.Buffer.AsSpan(0, frame.Length).CopyTo(destination.Span);
                        return frame.Length;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame.Buffer);
                }

                continue;
            }

            if (!await frames.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        MarkLost("The connection was closed.");
        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        socket.Dispose();
        try
        {
            await reading.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        while (frames.TryRead(out StreamFrameQueue.Frame frame))
        {
            ArrayPool<byte>.Shared.Return(frame.Buffer);
        }

        stop.Dispose();
    }

    private static readonly byte[] Padding = new byte[3];

    private async Task ReadLoopAsync()
    {
        byte[] buffer = new byte[TurnStreamFraming.MaxFrameLength];
        int buffered = 0;
        string reason = "The TURN server closed the connection.";
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(buffered), stop.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                buffered += read;
                int consumed = 0;
                while (true)
                {
                    TurnStreamFrameStatus status = TurnStreamFraming.TryGetFrameLength(
                        buffer.AsSpan(consumed, buffered - consumed),
                        out int frameLength);
                    if (status == TurnStreamFrameStatus.InvalidFrame)
                    {
                        reason = "The TURN server sent bytes that are neither STUN nor ChannelData.";
                        return;
                    }

                    if (status == TurnStreamFrameStatus.NeedMoreData || buffered - consumed < frameLength)
                    {
                        break;
                    }

                    byte[] copy = ArrayPool<byte>.Shared.Rent(frameLength);
                    buffer.AsSpan(consumed, frameLength).CopyTo(copy);
                    frames.Enqueue(new StreamFrameQueue.Frame(copy, frameLength));

                    consumed += frameLength;
                }

                if (consumed != 0)
                {
                    buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
                    buffered -= consumed;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reason = "The connection was closed.";
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or AuthenticationException)
        {
            reason = stop.IsCancellationRequested ? "The connection was closed." : "The connection to the TURN server failed: " + ex.Message;
        }
        finally
        {
            MarkLost(reason);
        }
    }

    private void MarkLost(string reason)
    {
        if (lost.Task.IsCompleted)
        {
            return;
        }

        LossReason ??= reason;
        frames.Complete();
        lost.TrySetResult();
    }
}

/// <summary>The TCP connect shared by TURN over TCP and TLS and by ICE-TCP.</summary>
internal static class StreamSockets
{
    /// <summary>
    /// Connects a TCP socket to <paramref name="remote"/> with Nagle off, from an ephemeral port of <paramref name="localAddress"/>
    /// when it is a specific address of the remote's family (RFC 6544 section 7.1: connections open from an unallocated port).
    /// </summary>
    /// <exception cref="SocketException">The connection failed.</exception>
    public static async ValueTask<Socket> ConnectTcpAsync(IPEndPoint remote, IPAddress? localAddress, CancellationToken cancellationToken)
    {
        var socket = new Socket(remote.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (localAddress is not null &&
                localAddress.AddressFamily == remote.AddressFamily &&
                !localAddress.Equals(IPAddress.Any) &&
                !localAddress.Equals(IPAddress.IPv6Any))
            {
                socket.Bind(new IPEndPoint(localAddress, 0));
            }

            await socket.ConnectAsync(remote, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The messages read from a stream connection (TURN over TCP or TLS, and ICE-TCP), waiting for their reader: bounded (the
/// oldest is dropped, as a datagram would be lost), pooled buffers, and one reader at a time, which waits without
/// allocating (one reusable <see cref="IValueTaskSource{TResult}"/>). Readers take turns: an ICE agent reads while it
/// runs, then the selected path, and a reader that stops cancels its wait first.
/// </summary>
internal sealed class StreamFrameQueue : IValueTaskSource<bool>
{
    private readonly int capacity;
    private readonly Queue<Frame> frames;
    private readonly object gate = new();
    private ManualResetValueTaskSourceCore<bool> waiter = new() { RunContinuationsAsynchronously = true };
    private CancellationTokenRegistration registration;
    private bool waiting;
    private bool completed;

    public StreamFrameQueue(int capacity)
    {
        this.capacity = capacity;
        frames = new Queue<Frame>(capacity);
    }

    /// <summary>Queues a message; when the queue is full the oldest message is dropped and its buffer returned.</summary>
    public void Enqueue(Frame frame)
    {
        Frame? dropped = null;
        lock (gate)
        {
            if (completed)
            {
                dropped = frame;
            }
            else
            {
                if (frames.Count == capacity)
                {
                    dropped = frames.Dequeue();
                }

                frames.Enqueue(frame);
            }
        }

        if (dropped is { } returned)
        {
            ArrayPool<byte>.Shared.Return(returned.Buffer);
        }

        Signal(true);
    }

    /// <summary>Ends the queue: messages already queued can still be read, then waits return false.</summary>
    public void Complete()
    {
        lock (gate)
        {
            completed = true;
        }

        Signal(false);
    }

    public bool TryRead(out Frame frame)
    {
        lock (gate)
        {
            return frames.TryDequeue(out frame);
        }
    }

    /// <summary>Waits until a message can be read (true) or the queue is complete and empty (false).</summary>
    /// <exception cref="InvalidOperationException">Another reader is already waiting.</exception>
    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        short version;
        lock (gate)
        {
            if (frames.Count != 0)
            {
                return new ValueTask<bool>(true);
            }

            if (completed)
            {
                return new ValueTask<bool>(false);
            }

            if (waiting)
            {
                throw new InvalidOperationException("The TURN connection already has a reader waiting.");
            }

            waiting = true;
            waiter.Reset();
            version = waiter.Version;
        }

        if (cancellationToken.CanBeCanceled)
        {
            // Registered outside the lock: the callback runs inline when the token is already cancelled.
            CancellationTokenRegistration registered = cancellationToken.UnsafeRegister(
                static (state, token) => ((StreamFrameQueue)state!).Cancel(token),
                this);
            bool stillWaiting;
            lock (gate)
            {
                stillWaiting = waiting;
                if (stillWaiting)
                {
                    registration = registered;
                }
            }

            if (!stillWaiting)
            {
                registered.Unregister();
            }
        }

        return new ValueTask<bool>(this, version);
    }

    bool IValueTaskSource<bool>.GetResult(short token) => waiter.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => waiter.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        waiter.OnCompleted(continuation, state, token, flags);

    private void Signal(bool result)
    {
        CancellationTokenRegistration registered;
        lock (gate)
        {
            if (!waiting)
            {
                return;
            }

            waiting = false;
            registered = registration;
            registration = default;
        }

        registered.Unregister();
        waiter.SetResult(result);
    }

    private void Cancel(CancellationToken token)
    {
        lock (gate)
        {
            if (!waiting)
            {
                return;
            }

            waiting = false;
            registration = default;
        }

        waiter.SetException(new OperationCanceledException(token));
    }

    /// <summary>One message in a pooled buffer.</summary>
    public readonly record struct Frame(byte[] Buffer, int Length);
}

/// <summary>
/// A datagram path to the TURN server over a <see cref="TurnServerTransport"/>: each datagram is one whole TURN message.
/// It never owns the transport, which belongs to the allocation.
/// </summary>
internal sealed class TurnServerPath : IDatagramPath
{
    private readonly TurnServerTransport transport;
    private readonly WebRtcAsyncEventQueue<PathStateChange> stateChanges = new();
    private readonly CancellationTokenSource closed = new();
    private readonly LinkedCancellationCache linkedCancellation = new();
    private int disposed;

    public TurnServerPath(TurnServerTransport transport)
    {
        this.transport = transport;
        stateChanges.Enqueue(new PathStateChange { State = PathState.Ready, At = DateTimeOffset.UtcNow, Reason = "TURN server path ready." });
    }

    public IPEndPoint LocalEndPoint => transport.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => transport.ServerEndPoint;

    public PathState State => Volatile.Read(ref disposed) != 0
        ? PathState.Closed
        : transport.IsLost ? PathState.Failed : PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        return stateChanges.ReadAsync(cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        int length;
        try
        {
            // Disposing the path ends a receive in progress, so the connection's next reader is not left waiting.
            length = Volatile.Read(ref disposed) != 0
                ? 0
                : await transport.ReceiveAsync(destination, linkedCancellation.Link(cancellationToken, closed.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && closed.IsCancellationRequested)
        {
            length = 0;
        }

        if (length <= 0)
        {
            if (transport.IsLost)
            {
                stateChanges.Enqueue(new PathStateChange { State = PathState.Failed, At = DateTimeOffset.UtcNow, Reason = "The connection to the TURN server is lost." });
                stateChanges.Complete();
            }

            return new DatagramReceiveResult
            {
                HasDatagram = false,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow
            };
        }

        return new DatagramReceiveResult
        {
            HasDatagram = true,
            BytesWritten = length,
            LocalEndPoint = LocalEndPoint,
            RemoteEndPoint = RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow,
            Hint = DatagramProtocolClassifier.Classify(destination.Span[..length])
        };
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        return transport.SendAsync(payload, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            closed.Cancel();
            stateChanges.Complete();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Log events of TURN relays over TCP and TLS and of relays that stop: ids 5700-5709, in the WebRTC peer connection
/// range 5700-5799. Servers appear as scheme, host, and port; TURN usernames and credentials are never written.
/// </summary>
internal static partial class TurnRelayLog
{
    [LoggerMessage(EventId = 5700, EventName = "TurnStreamRelayAllocated", Level = LogLevel.Debug,
        Message = "The TURN server {Server} allocated the relay {RelayEndPoint} over {Transport}.")]
    public static partial void StreamRelayAllocated(ILogger logger, string server, IPEndPoint? relayEndPoint, IceServerTransport transport);

    [LoggerMessage(EventId = 5701, EventName = "TurnStreamConnectFailed", Level = LogLevel.Warning,
        Message = "Connecting to the TURN server {Server} over {Transport} failed ({Reason}); no relay comes from it.")]
    public static partial void StreamConnectFailed(ILogger logger, string server, IceServerTransport transport, string reason);

    [LoggerMessage(EventId = 5702, EventName = "TurnTlsAuthenticationFailed", Level = LogLevel.Warning,
        Message = "The TLS handshake with the TURN server {Server} failed; check its certificate, or trust a private CA with TurnTlsOptions.RemoteCertificateValidation.")]
    public static partial void TlsAuthenticationFailed(ILogger logger, string server, Exception exception);

    [LoggerMessage(EventId = 5703, EventName = "TurnStreamRelayRefused", Level = LogLevel.Warning,
        Message = "The TURN server {Server} refused an allocation over {Transport}; check its credentials.")]
    public static partial void StreamRelayRefused(ILogger logger, string server, IceServerTransport transport);

    [LoggerMessage(EventId = 5704, EventName = "TurnStreamConnectionLost", Level = LogLevel.Warning,
        Message = "The {Transport} connection to the TURN server {Server} was lost ({Reason}); its relay {RelayEndPoint} and its candidate are removed.")]
    public static partial void StreamConnectionLost(ILogger logger, IceServerTransport transport, string server, string reason, IPEndPoint? relayEndPoint);

    [LoggerMessage(EventId = 5705, EventName = "TurnRelayExpired", Level = LogLevel.Warning,
        Message = "The relay {RelayEndPoint} on the TURN server {Server}, used by the selected pair, expired after its refreshes failed; its candidate is removed.")]
    public static partial void RelayExpired(ILogger logger, string server, IPEndPoint? relayEndPoint);

    [LoggerMessage(EventId = 5706, EventName = "TurnUnusedRelayExpired", Level = LogLevel.Debug,
        Message = "The relay {RelayEndPoint} on the TURN server {Server}, which no selected pair uses, expired; its candidate is removed.")]
    public static partial void UnusedRelayExpired(ILogger logger, string server, IPEndPoint? relayEndPoint);
}
