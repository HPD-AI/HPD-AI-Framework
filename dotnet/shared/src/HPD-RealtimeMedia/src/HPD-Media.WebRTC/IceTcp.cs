#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

/// <summary>
/// Selects whether ICE also runs over TCP (RFC 6544, active side): local <c>tcp active</c> host candidates are offered, and
/// each remote <c>tcp passive</c> candidate is paired with them, one TCP connection per pair opened by its check. UDP pairs
/// always rank above TCP pairs, and TCP pairs above relays, so TCP carries media only where UDP does not work, such as a
/// network that blocks outgoing UDP towards a server that listens for ICE over TCP. <see cref="IceGatheringPolicy.RelayOnly"/>
/// excludes it: nothing direct is paired then.
/// </summary>
public enum IceTcpPolicy
{
    /// <summary>ICE runs over UDP only; remote TCP candidates are ignored.</summary>
    Disabled = 0,

    /// <summary>
    /// ICE also runs over TCP: a <c>tcp active</c> host candidate is offered and remote <c>tcp passive</c> candidates are
    /// paired with it. Remote <c>tcp active</c> and <c>tcp so</c> candidates are still ignored, since this side never listens.
    /// </summary>
    Enabled = 1
}

/// <summary>The connection type of an ICE-TCP candidate (RFC 6544 section 4.5, <c>tcptype</c>).</summary>
public enum IceTcpType
{
    /// <summary>Not a TCP candidate.</summary>
    None = 0,

    /// <summary><c>tcptype active</c>: the candidate opens connections and accepts none; its port is 9 (discard) in SDP.</summary>
    Active = 1,

    /// <summary><c>tcptype passive</c>: the candidate accepts connections and opens none.</summary>
    Passive = 2,

    /// <summary><c>tcptype so</c>: the candidate opens connections simultaneously with its peer (simultaneous open).</summary>
    SimultaneousOpen = 3
}

/// <summary>How the media of a selected ICE candidate pair travels.</summary>
public enum IceCandidatePairTransport
{
    /// <summary>Directly over UDP.</summary>
    Udp = 0,

    /// <summary>Directly over one TCP connection (ICE-TCP, RFC 6544), each packet framed per RFC 4571.</summary>
    Tcp = 1,

    /// <summary>Through a TURN relay reached over UDP.</summary>
    RelayUdp = 2,

    /// <summary>Through a TURN relay reached over TCP.</summary>
    RelayTcp = 3,

    /// <summary>Through a TURN relay reached over TLS.</summary>
    RelayTls = 4
}

/// <summary>Classifies the start of an RFC 4571 frame.</summary>
public enum IceTcpFrameStatus
{
    /// <summary>The frame is complete in the buffer; its length is known.</summary>
    Success = 0,

    /// <summary>The length field or part of the payload is still missing; read more first.</summary>
    NeedMoreData = 1
}

/// <summary>
/// The framing of ICE-TCP (RFC 6544 section 7.1, RFC 4571 section 2): every STUN message, DTLS record datagram, and RTP or
/// RTCP packet on the connection is preceded by a 16-bit big-endian length. A length of zero codes the null packet, which
/// carries nothing and is skipped.
/// </summary>
public static class IceTcpFraming
{
    /// <summary>Gets the length of the length field.</summary>
    public const int HeaderLength = 2;

    /// <summary>Gets the longest payload a frame carries (the largest 16-bit length).</summary>
    public const int MaxPayloadLength = ushort.MaxValue;

    /// <summary>Gets the longest frame, length field included.</summary>
    public const int MaxFrameLength = HeaderLength + MaxPayloadLength;

    /// <summary>
    /// Reads the length of the frame at the start of <paramref name="buffered"/>, length field included, and reports whether
    /// the whole frame is buffered.
    /// </summary>
    /// <param name="buffered">The bytes read so far, starting at a frame boundary.</param>
    /// <param name="frameLength">The frame's length with its length field once the field is buffered; otherwise 0.</param>
    public static IceTcpFrameStatus TryGetFrameLength(ReadOnlySpan<byte> buffered, out int frameLength)
    {
        if (buffered.Length < HeaderLength)
        {
            frameLength = 0;
            return IceTcpFrameStatus.NeedMoreData;
        }

        frameLength = HeaderLength + BinaryPrimitives.ReadUInt16BigEndian(buffered);
        return buffered.Length >= frameLength ? IceTcpFrameStatus.Success : IceTcpFrameStatus.NeedMoreData;
    }

    /// <summary>Writes <paramref name="payload"/> as one frame: its length, then the payload.</summary>
    /// <returns>False when the payload is longer than <see cref="MaxPayloadLength"/> or the destination is too small.</returns>
    public static bool TryWriteFrame(ReadOnlySpan<byte> payload, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (payload.Length > MaxPayloadLength || destination.Length < HeaderLength + payload.Length)
        {
            return false;
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)payload.Length);
        payload.CopyTo(destination[HeaderLength..]);
        bytesWritten = HeaderLength + payload.Length;
        return true;
    }
}

/// <summary>
/// ICE-TCP candidate priorities (RFC 8445 section 5.1.2.1 with the RFC 6544 section 4.2 local preference): local preference
/// is <c>2^13 * direction-pref + other-pref</c>, with direction-pref 6 for an active host candidate. The type preference of
/// TCP host candidates is 90 and of TCP peer-reflexive ones 80 (as libwebrtc), below every UDP type preference, so both
/// agents rank UDP pairs above TCP pairs (RFC 8445 section 5.1.2.2 leaves transport preference to the agent).
/// </summary>
internal static class IceTcpPriority
{
    private const uint ActiveLocalPreference = (6u << 13) | 8191u;

    /// <summary>The priority of a <c>tcp active</c> host candidate of component 1.</summary>
    public const uint ActiveHost = (90u << 24) | (ActiveLocalPreference << 8) | 255u;

    /// <summary>The PRIORITY a check on a TCP pair carries: that of a peer-reflexive active candidate of component 1.</summary>
    public const uint ActivePeerReflexive = (80u << 24) | (ActiveLocalPreference << 8) | 255u;

    /// <summary>The port an active candidate shows in SDP (RFC 6544 section 4.5: 9, discard).</summary>
    public const int ActivePort = 9;
}

/// <summary>The outcomes of ICE-TCP pairs, the <c>outcome</c> tag of <c>hpd.webrtc.ice_tcp.pairs</c>.</summary>
internal static class IceTcpPairOutcome
{
    /// <summary>The pair was selected: media goes over its connection.</summary>
    public const string Selected = "selected";

    /// <summary>Its check could not open the TCP connection.</summary>
    public const string ConnectFailed = "connect_failed";

    /// <summary>The connection opened, but the check failed or timed out.</summary>
    public const string CheckFailed = "check_failed";

    /// <summary>The connection closed (or went out of sync) while ICE was checking.</summary>
    public const string Closed = "closed";

    /// <summary>The connection worked, but another pair was selected; it is closed (RFC 6544 section 8).</summary>
    public const string Unused = "unused";

    /// <summary>The connection of the selected pair was lost later; consent on the pair is lost.</summary>
    public const string Lost = "lost";
}

/// <summary>What the ICE-TCP connections of one ICE factory share: where they connect from, logging, and counters.</summary>
internal sealed class IceTcpContext
{
    private readonly Counter<long> pairs;
    private long dropped;

    public IceTcpContext(ILogger logger, IPAddress? bindAddress, Counter<long> pairs)
    {
        Logger = logger;
        BindAddress = bindAddress;
        this.pairs = pairs;
    }

    /// <summary>Gets the logger (the ICE factory's category).</summary>
    public ILogger Logger { get; }

    /// <summary>Gets the local address connections open from, or null for any.</summary>
    public IPAddress? BindAddress { get; }

    /// <summary>Gets the outbound packets every connection dropped because it did not drain.</summary>
    public long DroppedPackets => Interlocked.Read(ref dropped);

    public void CountDrop() => Interlocked.Increment(ref dropped);

    /// <summary>Counts a pair's outcome on <c>hpd.webrtc.ice_tcp.pairs</c>.</summary>
    public void Count(string outcome) => pairs.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}

/// <summary>
/// One ICE-TCP connection from an active candidate to a remote passive candidate (RFC 6544 section 7.1): RFC 4571 framing in
/// both directions. One read loop splits the stream into frames and queues them for one reader at a time (the ICE agent
/// while it checks, then the selected path), as <see cref="StreamFrameQueue"/> does for TURN over TCP. Sends never block:
/// frames go to a queue a writer drains, bounded in bytes (<see cref="SendQueueBytes"/>), and when the connection does not
/// drain, RTP and RTCP packets are dropped (and counted) instead of growing the queue; STUN and DTLS get some headroom beyond
/// it (<see cref="ControlHeadroomBytes"/>). The connection is lost when the peer closes
/// it, a read or write fails, or the stream goes out of sync (a frame that is not STUN, DTLS, RTP, or RTCP; or, before any
/// STUN arrived, anything but STUN, RFC 6544 section 7.1).
/// </summary>
internal sealed class IceTcpConnection : IAsyncDisposable
{
    /// <summary>
    /// The bytes of outbound frames (headers included) waiting for the writer, beyond which RTP and RTCP packets are dropped:
    /// 256 KiB. A byte bound holds the same time of media whatever its packet size, which a count of frames did not (128
    /// frames were 2.5 s of one 20 ms audio stream, and a fraction of a second of video).
    /// </summary>
    internal const int SendQueueBytes = 256 * 1024;

    /// <summary>Extra room for STUN and DTLS beyond <see cref="SendQueueBytes"/>: 32 KiB, so consent and the handshake are not starved by media.</summary>
    internal const int ControlHeadroomBytes = 32 * 1024;

    private const int ReceiveQueueCapacity = 512;
    private readonly Socket socket;
    private readonly NetworkStream stream;
    private readonly IceTcpContext context;
    private readonly StreamFrameQueue frames = new(ReceiveQueueCapacity);
    private readonly Channel<StreamFrameQueue.Frame> outbound =
        Channel.CreateUnbounded<StreamFrameQueue.Frame>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task reading;
    private readonly Task writing;
    private long queuedBytes;
    private long sent;
    private long dropped;
    private long episodeDropped;
    private int backpressured;
    private int disposed;
    private bool sawStun;

    private IceTcpConnection(Socket socket, IPEndPoint remote, IceTcpContext context)
    {
        this.socket = socket;
        this.context = context;
        stream = new NetworkStream(socket, ownsSocket: false);
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        RemoteEndPoint = remote;
        reading = Task.Run(ReadLoopAsync);
        writing = Task.Run(WriteLoopAsync);
    }

    public IPEndPoint LocalEndPoint { get; }

    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets a task that completes when the connection is lost or closed.</summary>
    public Task Lost => lost.Task;

    public bool IsLost => lost.Task.IsCompleted;

    /// <summary>Gets why the connection was lost, once it is.</summary>
    public string? LossReason { get; private set; }

    /// <summary>Gets a value indicating whether this side closed the connection (rather than losing it).</summary>
    public bool ClosedLocally { get; private set; }

    /// <summary>Gets a value indicating whether the stream went out of sync (and was closed for it).</summary>
    public bool OutOfSync { get; private set; }

    /// <summary>Gets the frames written to the connection.</summary>
    public long SentFrames => Interlocked.Read(ref sent);

    /// <summary>Gets the outbound packets dropped because the connection did not drain.</summary>
    public long DroppedFrames => Interlocked.Read(ref dropped);

    /// <summary>Gets the bytes of outbound frames, headers included, queued for the writer now.</summary>
    internal long QueuedBytes => Interlocked.Read(ref queuedBytes);

    /// <summary>Opens a connection to <paramref name="remote"/> from <see cref="IceTcpContext.BindAddress"/>.</summary>
    /// <exception cref="SocketException">The connection was refused or failed.</exception>
    public static async ValueTask<IceTcpConnection> ConnectAsync(IPEndPoint remote, IceTcpContext context, CancellationToken cancellationToken)
    {
        Socket socket = await StreamSockets.ConnectTcpAsync(remote, context.BindAddress, cancellationToken).ConfigureAwait(false);
        return new IceTcpConnection(socket, remote, context);
    }

    /// <summary>Creates the datagram path of a selected pair over this connection; disposing the path closes the connection.</summary>
    public IDatagramPath CreatePath() => new IceTcpPath(this);

    /// <summary>
    /// Queues one packet to send as a frame. Never blocks: when the connection does not drain, an RTP or RTCP packet that would
    /// take the queue beyond <see cref="SendQueueBytes"/> is dropped and counted (STUN and DTLS beyond the headroom too).
    /// </summary>
    /// <returns>False when the packet was dropped, or the connection is lost.</returns>
    public bool TrySend(ReadOnlySpan<byte> payload)
    {
        if (IsLost || payload.Length > IceTcpFraming.MaxPayloadLength)
        {
            return false;
        }

        bool media = !payload.IsEmpty && payload[0] is >= 128 and <= 191;
        int length = IceTcpFraming.HeaderLength + payload.Length;
        long limit = media ? SendQueueBytes : SendQueueBytes + ControlHeadroomBytes;
        if (Interlocked.Add(ref queuedBytes, length) > limit)
        {
            Interlocked.Add(ref queuedBytes, -length);
            Interlocked.Increment(ref dropped);
            Interlocked.Increment(ref episodeDropped);
            context.CountDrop();
            if (Interlocked.Exchange(ref backpressured, 1) == 0)
            {
                IceTcpLog.Backpressure(context.Logger, RemoteEndPoint);
            }

            return false;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        _ = IceTcpFraming.TryWriteFrame(payload, buffer, out _);
        if (!outbound.Writer.TryWrite(new StreamFrameQueue.Frame(buffer, length)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            Interlocked.Add(ref queuedBytes, -length);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Receives the next frame's payload into <paramref name="destination"/> and returns its length, or 0 once the
    /// connection is lost and every frame was read. A payload longer than <paramref name="destination"/> is skipped.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken)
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

    /// <summary>Closes the connection; queued outbound frames are discarded.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (!IsLost)
        {
            ClosedLocally = true;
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
            await Task.WhenAll(reading, writing).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        while (frames.TryRead(out StreamFrameQueue.Frame frame))
        {
            ArrayPool<byte>.Shared.Return(frame.Buffer);
        }

        DrainOutbound();
        stop.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        byte[] buffer = new byte[IceTcpFraming.MaxFrameLength];
        int buffered = 0;
        string reason = "The peer closed the connection.";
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
                while (IceTcpFraming.TryGetFrameLength(buffer.AsSpan(consumed, buffered - consumed), out int frameLength) == IceTcpFrameStatus.Success)
                {
                    ReadOnlySpan<byte> payload = buffer.AsSpan(consumed + IceTcpFraming.HeaderLength, frameLength - IceTcpFraming.HeaderLength);
                    consumed += frameLength;
                    if (payload.IsEmpty)
                    {
                        // RFC 4571 section 2: the null packet.
                        continue;
                    }

                    if (!Accept(payload, out string? refusal))
                    {
                        reason = refusal!;
                        return;
                    }

                    byte[] copy = ArrayPool<byte>.Shared.Rent(payload.Length);
                    payload.CopyTo(copy);
                    frames.Enqueue(new StreamFrameQueue.Frame(copy, payload.Length));
                }

                if (consumed != 0)
                {
                    buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
                    buffered -= consumed;
                }
            }

            if (buffered != 0 && !stop.IsCancellationRequested)
            {
                reason = "The peer closed the connection in the middle of a frame.";
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reason = "The connection was closed.";
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            reason = stop.IsCancellationRequested ? "The connection was closed." : "Reading failed: " + ex.Message;
        }
        finally
        {
            MarkLost(reason);
        }
    }

    /// <summary>
    /// Checks a frame against RFC 7983: RFC 4571 has no frame markers, so a receiver watches the content (section 2), and
    /// anything but STUN, DTLS, RTP, or RTCP means the stream is out of sync. Before any STUN arrived, only STUN is
    /// accepted (RFC 6544 section 7.1: a connection whose first response is not STUN is closed).
    /// </summary>
    private bool Accept(ReadOnlySpan<byte> payload, out string? refusal)
    {
        DatagramProtocolHint hint = DatagramProtocolClassifier.Classify(payload);
        if (hint == DatagramProtocolHint.Stun)
        {
            sawStun = true;
            refusal = null;
            return true;
        }

        if (hint == DatagramProtocolHint.Unknown)
        {
            OutOfSync = true;
            IceTcpLog.OutOfSync(context.Logger, RemoteEndPoint);
            refusal = "The stream is out of sync: a frame is not STUN, DTLS, RTP or RTCP.";
            return false;
        }

        if (!sawStun)
        {
            OutOfSync = true;
            refusal = "The first frame on the connection was not STUN (RFC 6544 section 7.1).";
            return false;
        }

        refusal = null;
        return true;
    }

    private async Task WriteLoopAsync()
    {
        ChannelReader<StreamFrameQueue.Frame> reader = outbound.Reader;
        try
        {
            while (await reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out StreamFrameQueue.Frame frame))
                {
                    try
                    {
                        await stream.WriteAsync(frame.Buffer.AsMemory(0, frame.Length), stop.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref sent);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(frame.Buffer);
                        Interlocked.Add(ref queuedBytes, -frame.Length);
                    }
                }

                if (Volatile.Read(ref queuedBytes) == 0 && Interlocked.Exchange(ref backpressured, 0) == 1)
                {
                    IceTcpLog.BackpressureRelieved(context.Logger, RemoteEndPoint, Interlocked.Exchange(ref episodeDropped, 0));
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            MarkLost(stop.IsCancellationRequested ? "The connection was closed." : "Writing failed: " + ex.Message);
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
        outbound.Writer.TryComplete();
        lost.TrySetResult();
        if (Volatile.Read(ref disposed) == 0)
        {
            // The peer closed it, or it failed: unblock a write that waits for a peer that no longer reads.
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private void DrainOutbound()
    {
        while (outbound.Reader.TryRead(out StreamFrameQueue.Frame frame))
        {
            ArrayPool<byte>.Shared.Return(frame.Buffer);
            Interlocked.Add(ref queuedBytes, -frame.Length);
        }
    }
}

/// <summary>
/// The datagram path of a selected ICE-TCP pair: each datagram is one frame's payload. It owns the connection: disposing
/// the path closes it. Sends never block (see <see cref="IceTcpConnection.TrySend"/>); once the connection is lost, the
/// path reports <see cref="PathState.Failed"/> and its receives complete.
/// </summary>
internal sealed class IceTcpPath : IDatagramPath
{
    private readonly IceTcpConnection connection;
    private readonly WebRtcAsyncEventQueue<PathStateChange> stateChanges = new();
    private readonly CancellationTokenSource closed = new();
    private readonly LinkedCancellationCache linkedCancellation = new();
    private int disposed;
    private int failedReported;

    public IceTcpPath(IceTcpConnection connection)
    {
        this.connection = connection;
        stateChanges.Enqueue(new PathStateChange { State = PathState.Ready, At = DateTimeOffset.UtcNow, Reason = "ICE-TCP path ready." });
    }

    public IceTcpConnection Connection => connection;

    public IPEndPoint LocalEndPoint => connection.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => connection.RemoteEndPoint;

    public PathState State => Volatile.Read(ref disposed) != 0
        ? PathState.Closed
        : connection.IsLost ? PathState.Failed : PathState.Ready;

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
            length = Volatile.Read(ref disposed) != 0
                ? 0
                : await connection.ReceiveAsync(destination, linkedCancellation.Link(cancellationToken, closed.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && closed.IsCancellationRequested)
        {
            length = 0;
        }

        if (length <= 0)
        {
            if (connection.IsLost && Interlocked.Exchange(ref failedReported, 1) == 0)
            {
                stateChanges.Enqueue(new PathStateChange
                {
                    State = PathState.Failed,
                    At = DateTimeOffset.UtcNow,
                    Reason = "The ICE-TCP connection is lost: " + (connection.LossReason ?? "closed.")
                });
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

    /// <summary>Queues the datagram as one frame; it is dropped when the connection does not drain or is lost.</summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = connection.TrySend(payload.Span);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        closed.Cancel();
        stateChanges.Complete();
        await connection.DisposeAsync().ConfigureAwait(false);
        linkedCancellation.Dispose();
        closed.Dispose();
    }
}

/// <summary>
/// Log events of ICE-TCP (RFC 6544): ids 5738-5749, in the WebRTC peer connection range 5700-5799, under the ICE factory's
/// category <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>. Nothing is logged per packet: backpressure is logged when
/// it starts and when it ends, with the count dropped in between.
/// </summary>
internal static partial class IceTcpLog
{
    [LoggerMessage(EventId = 5738, EventName = "IceTcpCandidateOffered", Level = LogLevel.Debug,
        Message = "ICE-TCP: the active host candidate {Address} (port 9, RFC 6544) is offered; checks open connections from it to the peer's passive candidates.")]
    public static partial void CandidateOffered(ILogger logger, IPAddress address);

    [LoggerMessage(EventId = 5739, EventName = "IceTcpConnectFailed", Level = LogLevel.Debug,
        Message = "ICE-TCP: connecting to {RemoteEndPoint} failed ({Reason}); the pair failed.")]
    public static partial void ConnectFailed(ILogger logger, IPEndPoint remoteEndPoint, string reason);

    [LoggerMessage(EventId = 5740, EventName = "IceTcpConnected", Level = LogLevel.Debug,
        Message = "ICE-TCP: connected from {LocalEndPoint} to {RemoteEndPoint}; checks run over it with RFC 4571 framing.")]
    public static partial void Connected(ILogger logger, IPEndPoint localEndPoint, IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5741, EventName = "IceTcpPairSelected", Level = LogLevel.Information,
        Message = "ICE-TCP: the TCP pair {LocalEndPoint} -> {RemoteEndPoint} is selected; STUN, DTLS and media go over it, framed per RFC 4571.")]
    public static partial void PairSelected(ILogger logger, IPEndPoint localEndPoint, IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5742, EventName = "IceTcpConnectionClosedWhileChecking", Level = LogLevel.Debug,
        Message = "ICE-TCP: the connection to {RemoteEndPoint} closed while ICE was checking ({Reason}); the pair failed.")]
    public static partial void ClosedWhileChecking(ILogger logger, IPEndPoint remoteEndPoint, string reason);

    [LoggerMessage(EventId = 5743, EventName = "IceTcpSelectedConnectionLost", Level = LogLevel.Warning,
        Message = "ICE-TCP: the selected connection to {RemoteEndPoint} was lost ({Reason}); consent on the pair is lost.")]
    public static partial void SelectedConnectionLost(ILogger logger, IPEndPoint remoteEndPoint, string reason);

    [LoggerMessage(EventId = 5744, EventName = "IceTcpOutOfSync", Level = LogLevel.Warning,
        Message = "ICE-TCP: {RemoteEndPoint} sent a frame that is not STUN, DTLS, RTP or RTCP; the stream is out of sync and the connection is closed.")]
    public static partial void OutOfSync(ILogger logger, IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5745, EventName = "IceTcpBackpressure", Level = LogLevel.Warning,
        Message = "ICE-TCP: the connection to {RemoteEndPoint} is not draining; outbound RTP and RTCP packets are dropped until it does.")]
    public static partial void Backpressure(ILogger logger, IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5746, EventName = "IceTcpBackpressureRelieved", Level = LogLevel.Information,
        Message = "ICE-TCP: the connection to {RemoteEndPoint} drains again; {Dropped} outbound packets were dropped meanwhile.")]
    public static partial void BackpressureRelieved(ILogger logger, IPEndPoint remoteEndPoint, long dropped);

    [LoggerMessage(EventId = 5747, EventName = "IceTcpSelectedConnectionClosed", Level = LogLevel.Debug,
        Message = "ICE-TCP: the selected connection to {RemoteEndPoint} closed: {Sent} frames sent, {Dropped} outbound packets dropped on backpressure.")]
    public static partial void SelectedConnectionClosed(ILogger logger, IPEndPoint remoteEndPoint, long sent, long dropped);

    [LoggerMessage(EventId = 5748, EventName = "IceTcpExcludedByRelayOnly", Level = LogLevel.Debug,
        Message = "ICE-TCP is enabled, but the relay-only policy excludes it: no TCP candidate is offered or paired.")]
    public static partial void ExcludedByRelayOnly(ILogger logger);
}
