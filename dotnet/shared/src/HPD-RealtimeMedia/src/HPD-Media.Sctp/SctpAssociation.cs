#nullable enable

using System.Buffers;
using System.Security.Cryptography;
using System.Threading.Channels;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sctp;

/// <summary>
/// An SCTP association over a secure datagram transport (RFC 8261, SCTP over DTLS) carrying negotiated WebRTC data
/// channels (RFC 8831): one association per DTLS connection, single-homed, port 5000 by default.
/// </summary>
/// <remarks>
/// <para>
/// <b>Protocol.</b> RFC 9260: setup with a state cookie signed by HMAC-SHA256 (both sides may initiate; an initiation
/// collision resolves to one association), DATA and SACK with gap reports and duplicate TSNs, retransmission with an RFC
/// 6298 RTO, fast retransmit, congestion control (slow start, congestion avoidance, fast recovery), the receiver window,
/// message fragmentation and reassembly, ordered and unordered delivery, round robin across streams, the SHUTDOWN sequence,
/// ABORT and ERROR, and CRC32c on every packet. RFC 3758 FORWARD TSN for partially reliable channels (retransmit and
/// lifetime limits, RFC 7496), and RFC 6525 outgoing stream reset when a channel closes. There are no heartbeats: ICE
/// consent watches the path, and excessive data retransmissions end the association.
/// </para>
/// <para>
/// <b>Use.</b> Create it, open channels with <see cref="OpenNegotiatedAsync"/> (before or after starting; channels opened
/// before the association is up receive what the peer sends at once), and <see cref="Start"/> it on the transport of a
/// completed DTLS handshake. <see cref="ShutdownAsync"/> ends it gracefully; <see cref="DisposeAsync"/> aborts it if it is
/// still up and closes the transport. The transport closing (DTLS <c>close_notify</c> or an alert) ends it with a reason.
/// </para>
/// <para>Every member is thread-safe. No application code runs on the association's loops or timers.</para>
/// </remarks>
public sealed partial class SctpAssociation : IAsyncDisposable
{
    private const ushort LocalStreamCount = 65535;
    private const int OutboundPacketQueue = 1024;
    private const int ReceiveBufferBytes = 65536;
    private static readonly TimeSpan TelemetryInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(5);

    private readonly SctpAssociationOptions options;
    private readonly object gate = new();
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly SctpMetrics metrics;
    private readonly byte[] cookieKey = RandomNumberGenerator.GetBytes(32);
    private readonly TaskCompletionSource establishedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource closedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<ushort, DataChannel> channels = [];
    private readonly ControlQueue control = new();
    private readonly ITimer t1Timer;
    private readonly ITimer t2Timer;
    private readonly ITimer t3Timer;
    private readonly ITimer ackTimer;
    private readonly ITimer reconfigTimer;
    private ISctpPacketSink? sink;
    private byte[] packetBuffer;
    private int packetSize;
    private volatile SctpAssociationState state;
    private string? closeReason;
    private bool passive;
    private ushort remotePort;
    private long remoteMaxMessageSize;

    // Transport mode.
    private ISecureApplicationDataTransport? transport;
    private Channel<(byte[] Buffer, int Length)>? outboundPackets;
    private CancellationTokenSource? stopLoops;
    private Task sendLoop = Task.CompletedTask;
    private Task receiveLoop = Task.CompletedTask;
    private int disposed;

    // Tags and peer capabilities.
    private uint localTag;
    private uint peerTag;
    private uint localTieTag;
    private uint peerTieTag;
    private uint localInitialTsn;
    private ushort peerInboundStreams = LocalStreamCount;
    private bool peerForwardTsn;
    private bool peerReconfig;
    private bool collision;

    // Setup.
    private int initRetransmissions;
    private byte[]? cookieToEcho;
    private uint cookiePreservativeMs;
    private TimeSpan t1Interval;

    // Telemetry.
    private long telemetryAt;
    private long logAt;
    private long retransmittedTotal;
    private long retransmittedPending;
    private long retransmittedSinceLog;
    private long timeoutsSinceLog;
    private long fastRetransmitsSinceLog;
    private long malformedSinceLog;
    private readonly long[] droppedPending = new long[6];
    private readonly long[] droppedSinceLog = new long[6];

    /// <summary>Initializes a new association; it does nothing until <see cref="Start"/>.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public SctpAssociation(SctpAssociationOptions? options = null)
    {
        this.options = options ?? new SctpAssociationOptions();
        this.options.Validate();
        time = this.options.TimeProvider;
        logger = (this.options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(SctpLog.Category);
        metrics = SctpMetrics.Get(this.options.MeterFactory);
        remoteMaxMessageSize = this.options.RemoteMaxMessageSize;
        remotePort = this.options.RemotePort;
        packetSize = this.options.MaxPacketSize;
        packetBuffer = new byte[packetSize];
        rto = this.options.RtoInitial;
        t1Interval = this.options.RtoInitial;
        t1Timer = time.CreateTimer(static s => ((SctpAssociation)s!).OnT1Timer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        t2Timer = time.CreateTimer(static s => ((SctpAssociation)s!).OnT2Timer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        t3Timer = time.CreateTimer(static s => ((SctpAssociation)s!).OnT3Timer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ackTimer = time.CreateTimer(static s => ((SctpAssociation)s!).OnAckTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        reconfigTimer = time.CreateTimer(static s => ((SctpAssociation)s!).OnReconfigTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        telemetryAt = time.GetTimestamp();
        logAt = telemetryAt;
    }

    /// <summary>Gets the association state.</summary>
    public SctpAssociationState State => state;

    /// <summary>Gets why the association closed, or null while it is not closed.</summary>
    public string? CloseReason
    {
        get
        {
            lock (gate)
            {
                return closeReason;
            }
        }
    }

    /// <summary>Gets the largest message the peer accepts (its <c>a=max-message-size</c>); 0 for no limit.</summary>
    public long RemoteMaxMessageSize => Interlocked.Read(ref remoteMaxMessageSize);

    /// <summary>Gets the DATA chunks retransmitted so far.</summary>
    public long RetransmittedChunks
    {
        get
        {
            lock (gate)
            {
                return retransmittedTotal;
            }
        }
    }

    /// <summary>Gets the current congestion window in bytes.</summary>
    internal long CongestionWindow
    {
        get
        {
            lock (gate)
            {
                return cwnd;
            }
        }
    }

    internal long SlowStartThreshold
    {
        get
        {
            lock (gate)
            {
                return ssthresh;
            }
        }
    }

    internal TimeSpan RetransmissionTimeout
    {
        get
        {
            lock (gate)
            {
                return rto;
            }
        }
    }

    internal int PacketSize => packetSize;

    internal uint LocalVerificationTag => localTag;

    internal uint PeerVerificationTag => peerTag;

    /// <summary>
    /// Sets the largest message the peer accepts, as its description's <c>a=max-message-size</c> says (0: no limit). Sends
    /// larger than it are refused from now on.
    /// </summary>
    public void SetRemoteMaxMessageSize(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        Interlocked.Exchange(ref remoteMaxMessageSize, bytes);
    }

    /// <summary>
    /// Starts the association on the application data transport of a completed DTLS handshake and sends INIT (RFC 8261
    /// lets either side initiate; when both do, the collision resolves to one association). The association owns the
    /// transport from now on and disposes it when it ends.
    /// </summary>
    /// <param name="transport">The application data of the DTLS association.</param>
    /// <param name="remotePort">The peer's SCTP port from its description (<c>a=sctp-port</c>), or null for <see cref="SctpAssociationOptions.RemotePort"/>.</param>
    /// <exception cref="InvalidOperationException">The association was already started.</exception>
    public void Start(ISecureApplicationDataTransport transport, ushort? remotePort = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (remotePort == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(remotePort), "The SCTP port must not be 0.");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        lock (gate)
        {
            if (state != SctpAssociationState.New || sink is not null)
            {
                throw new InvalidOperationException("The association was already started.");
            }

            this.transport = transport;
            this.remotePort = remotePort ?? options.RemotePort;
            stopLoops = new CancellationTokenSource();
            outboundPackets = Channel.CreateBounded<(byte[], int)>(new BoundedChannelOptions(OutboundPacketQueue)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            SetPacketSize(Math.Min(options.MaxPacketSize, transport.MaximumPayloadSize));
            sink = new TransportSink(this);
            sendLoop = SendLoopAsync(outboundPackets.Reader);
            receiveLoop = ReceiveLoopAsync(transport, stopLoops.Token);
            ConnectLocked();
        }
    }

    /// <summary>Starts the association on an in-process sink (tests and simulations): packets go to it, and <see cref="HandlePacket"/> feeds the peer's.</summary>
    internal void StartForTesting(ISctpPacketSink packetSink, bool initiate, int? maxPacketSize = null)
    {
        lock (gate)
        {
            sink = packetSink;
            SetPacketSize(maxPacketSize ?? options.MaxPacketSize);
            if (initiate)
            {
                ConnectLocked();
            }
            else
            {
                passive = true;
            }
        }
    }

    /// <summary>
    /// Opens a negotiated data channel: the peer opens the same id with the same options (RFC 8831 section 6.5). The channel
    /// receives at once; the task completes with it open when the association is established.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="InvalidOperationException">A channel with the id is open or still closing.</exception>
    /// <exception cref="SctpAssociationException">The association ended or could not be set up.</exception>
    public async ValueTask<DataChannel> OpenNegotiatedAsync(DataChannelOptions channelOptions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channelOptions);
        channelOptions.Validate();
        DataChannel channel;
        lock (gate)
        {
            if (state == SctpAssociationState.Closed)
            {
                throw new SctpAssociationException("The SCTP association is closed: " + closeReason);
            }

            if (channels.ContainsKey(channelOptions.Id))
            {
                throw new InvalidOperationException($"Data channel {channelOptions.Id} is open or still closing; a stream id is reused only after both directions were reset.");
            }

            channel = new DataChannel(this, channelOptions);
            channels.Add(channelOptions.Id, channel);
            if (IsEstablishedLike(state))
            {
                OpenChannelLocked(channel);
            }
        }

        try
        {
            await establishedSignal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CloseChannel(channel);
            throw;
        }

        return channel;
    }

    /// <summary>Waits until the association is established.</summary>
    /// <exception cref="SctpAssociationException">The association ended or could not be set up.</exception>
    public Task WaitForEstablishedAsync(CancellationToken cancellationToken = default) => establishedSignal.Task.WaitAsync(cancellationToken);

    /// <summary>Waits until the association is closed (shut down, aborted, failed, or its transport closed).</summary>
    public Task WaitForClosedAsync(CancellationToken cancellationToken = default) => closedSignal.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Shuts the association down gracefully (RFC 9260 section 9.2): no more sends, queued data is sent and acknowledged,
    /// then SHUTDOWN, SHUTDOWN ACK and SHUTDOWN COMPLETE. Completes when the association is closed.
    /// </summary>
    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            BeginShutdownLocked();
            Flush();
        }

        return closedSignal.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Tells the association its path changed (an ICE restart selected another pair): the congestion state starts over as
    /// RFC 8261 section 6.1 recommends. The association itself, its channels and their data carry on.
    /// </summary>
    public void OnPathChanged()
    {
        lock (gate)
        {
            if (state != SctpAssociationState.Closed)
            {
                ResetCongestionLocked();
            }
        }
    }

    /// <summary>Aborts the association if it is up (ABORT with a user-initiated cause), then closes the transport.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lock (gate)
        {
            if (state != SctpAssociationState.Closed)
            {
                AbortLocked("the association was disposed", sendAbort: state != SctpAssociationState.New);
            }
        }

        outboundPackets?.Writer.TryComplete();
        try
        {
            // Let the ABORT reach the transport before it closes.
            await sendLoop.WaitAsync(TimeSpan.FromSeconds(1), TimeProvider.System).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (stopLoops is not null)
        {
            await stopLoops.CancelAsync().ConfigureAwait(false);
        }

        if (transport is not null)
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await receiveLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        await t1Timer.DisposeAsync().ConfigureAwait(false);
        await t2Timer.DisposeAsync().ConfigureAwait(false);
        await t3Timer.DisposeAsync().ConfigureAwait(false);
        await ackTimer.DisposeAsync().ConfigureAwait(false);
        await reconfigTimer.DisposeAsync().ConfigureAwait(false);
        stopLoops?.Dispose();
    }

    private static bool IsEstablishedLike(SctpAssociationState value) =>
        value is SctpAssociationState.Established or SctpAssociationState.ShutdownPending or SctpAssociationState.ShutdownReceived or SctpAssociationState.ShutdownSent;

    private void SetPacketSize(int size)
    {
        packetSize = Math.Clamp(size, 256, options.MaxPacketSize) & ~3;
        packetBuffer = new byte[packetSize];
        ResetCongestionLocked();
    }

    private void SendPacket(ReadOnlySpan<byte> packet) => sink?.Send(packet);

    // ---- transport loops ----

    private sealed class TransportSink(SctpAssociation owner) : ISctpPacketSink
    {
        public void Send(ReadOnlySpan<byte> packet)
        {
            if (owner.outboundPackets is not { } queue)
            {
                return;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(packet.Length);
            packet.CopyTo(buffer);
            if (!queue.Writer.TryWrite((buffer, packet.Length)))
            {
                // The transport is not draining: the packet is lost like on the wire, and SCTP retransmits.
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private async Task SendLoopAsync(ChannelReader<(byte[] Buffer, int Length)> reader)
    {
        await Task.Yield();
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out (byte[] Buffer, int Length) packet))
            {
                try
                {
                    await transport!.SendAsync(packet.Buffer.AsMemory(0, packet.Length)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A packet the transport refuses is lost; retransmission or the transport's close handles the rest.
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(packet.Buffer);
                }
            }
        }
    }

    private async Task ReceiveLoopAsync(ISecureApplicationDataTransport source, CancellationToken cancellationToken)
    {
        await Task.Yield();
        byte[] buffer = new byte[ReceiveBufferBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            SecureApplicationDataReceiveResult result;
            try
            {
                result = await source.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                OnTransportClosed(SecureApplicationDataCloseKind.TransportClosed, ex.Message);
                return;
            }

            if (result.IsClosed)
            {
                OnTransportClosed(result.CloseKind, result.CloseReason ?? "no reason given");
                return;
            }

            HandlePacket(buffer.AsSpan(0, result.BytesWritten));
        }
    }

    private void OnTransportClosed(SecureApplicationDataCloseKind kind, string reason)
    {
        lock (gate)
        {
            if (state == SctpAssociationState.Closed)
            {
                return;
            }

            string kindText = kind switch
            {
                SecureApplicationDataCloseKind.CloseNotify => "close_notify",
                SecureApplicationDataCloseKind.Alert => "alert",
                SecureApplicationDataCloseKind.Disposed => "disposed",
                _ => "transport closed"
            };
            SctpLog.TransportClosed(logger, kindText, reason);
            CloseLocked("the DTLS transport closed (" + kindText + ": " + reason + ")", failed: true);
        }
    }

    // ---- teardown ----

    /// <summary>Ends the association: timers stop, channels close, waiters fail or complete, buffers return to the pool.</summary>
    private void CloseLocked(string reason, bool failed)
    {
        if (state == SctpAssociationState.Closed)
        {
            return;
        }

        bool wasEstablished = state is not (SctpAssociationState.New or SctpAssociationState.CookieWait or SctpAssociationState.CookieEchoed);
        state = SctpAssociationState.Closed;
        closeReason = reason;
        StopTimer(t1Timer);
        StopTimer(t2Timer);
        StopTimer(t3Timer);
        StopTimer(ackTimer);
        StopTimer(reconfigTimer);
        ReleaseSendState();
        ReleaseReceiveState();
        foreach (DataChannel channel in channels.Values)
        {
            channel.MarkClosed(reason);
            FailSendWaiters(channel, reason);
            SctpLog.ChannelClosed(logger, channel.Id, channel.Label, reason);
        }

        channels.Clear();
        FlushTelemetry(time.GetTimestamp(), force: true);
        var exception = new SctpAssociationException(failed || !wasEstablished ? "The SCTP association ended: " + reason : "The SCTP association shut down.");
        if (establishedSignal.TrySetException(exception))
        {
            _ = establishedSignal.Task.Exception;
        }

        closedSignal.TrySetResult();
        outboundPackets?.Writer.TryComplete();
        if (transport is not null && Volatile.Read(ref disposed) == 0)
        {
            // The DTLS connection carries nothing else for the association; close it (close_notify) off the lock.
            ISecureApplicationDataTransport closing = transport;
            _ = Task.Run(async () =>
            {
                try
                {
                    await sendLoop.WaitAsync(TimeSpan.FromSeconds(1), TimeProvider.System).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                try
                {
                    await closing.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            });
        }
    }

    private void StopTimer(ITimer timer) => timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void ArmTimer(ITimer timer, TimeSpan due) => timer.Change(due <= TimeSpan.Zero ? TimeSpan.FromTicks(1) : due, Timeout.InfiniteTimeSpan);

    // ---- telemetry ----

    private void CountDropped(SctpDropReason reason, DataChannel? channel, bool sent)
    {
        droppedPending[(int)reason]++;
        droppedSinceLog[(int)reason]++;
        if (channel is not null)
        {
            if (sent)
            {
                channel.CountDroppedSent();
            }
            else
            {
                channel.CountDroppedReceived();
            }
        }
    }

    private void CountRetransmission(bool fast)
    {
        retransmittedTotal++;
        retransmittedPending++;
        retransmittedSinceLog++;
        if (fast)
        {
            fastRetransmitsSinceLog++;
        }
    }

    /// <summary>Adds the batched counts to the instruments at most once a second, and logs at most once per five seconds.</summary>
    private void FlushTelemetry(long now, bool force)
    {
        if (!force && now - telemetryAt < Ticks.From(time, TelemetryInterval))
        {
            return;
        }

        telemetryAt = now;
        if (retransmittedPending > 0)
        {
            metrics.Retransmissions.Add(retransmittedPending);
            retransmittedPending = 0;
        }

        for (int i = 0; i < droppedPending.Length; i++)
        {
            metrics.AddDropped((SctpDropReason)i, droppedPending[i]);
            droppedPending[i] = 0;
        }

        if (!force && now - logAt < Ticks.From(time, LogInterval))
        {
            return;
        }

        double seconds = Ticks.ToSpan(time, now - logAt).TotalSeconds;
        logAt = now;
        if (retransmittedSinceLog > 0)
        {
            SctpLog.Retransmissions(logger, retransmittedSinceLog, seconds, timeoutsSinceLog, fastRetransmitsSinceLog, cwnd, (long)rto.TotalMilliseconds);
            retransmittedSinceLog = 0;
            timeoutsSinceLog = 0;
            fastRetransmitsSinceLog = 0;
        }

        if (malformedSinceLog > 0)
        {
            SctpLog.MalformedPackets(logger, malformedSinceLog, seconds);
            malformedSinceLog = 0;
        }

        long dropped = 0;
        foreach (long count in droppedSinceLog)
        {
            dropped += count;
        }

        if (dropped > 0)
        {
            SctpLog.MessagesDropped(logger, seconds, droppedSinceLog[0], droppedSinceLog[1], droppedSinceLog[2], droppedSinceLog[3], droppedSinceLog[4], droppedSinceLog[5]);
            Array.Clear(droppedSinceLog);
        }
    }
}
