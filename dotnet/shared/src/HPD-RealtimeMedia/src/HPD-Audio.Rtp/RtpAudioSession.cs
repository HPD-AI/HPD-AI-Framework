#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtcp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

/// <summary>
/// Configures how <see cref="RtpAudioSession"/> paces outbound audio: frames written faster than
/// real time, such as a speech synthesizer's burst, are queued and sent one frame duration apart.
/// </summary>
public sealed record RtpPacingOptions
{
    /// <summary>
    /// Gets how much encoded audio the queue holds. Beyond it <see cref="IAudioFrameSink.TryWrite"/>
    /// returns false and <see cref="IAudioSink.WriteAsync"/> waits for room. The default is 2 s.
    /// </summary>
    public TimeSpan MaxQueuedDuration { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Configures <see cref="RtpAudioSession"/>.
/// </summary>
public sealed class RtpAudioSessionOptions
{
    /// <summary>Gets the path media travels on. The session owns reading it from start to dispose.</summary>
    public required IDatagramPath Path { get; init; }

    /// <summary>
    /// Gets how the session gets its packet protection: <see cref="RtpKeying.None"/> for plain RTP, or
    /// a keying such as DTLS-SRTP that runs on the session's keying view of the path.
    /// </summary>
    public required IRtpKeying Keying { get; init; }

    /// <summary>Gets the negotiated audio media map of the current media generation.</summary>
    public required RtpAudioMediaMap MediaMap { get; init; }

    /// <summary>Gets the codec factory that creates decoders and encoders for negotiated formats.</summary>
    public required IAudioCodecFactory Codecs { get; init; }

    /// <summary>Gets the payload type to send, or null for the first negotiated payload type.</summary>
    public byte? SendPayloadType { get; init; }

    /// <summary>Gets the local RTP SSRC, or null for a random one.</summary>
    public uint? LocalSsrc { get; init; }

    /// <summary>Gets how many decoded frames <see cref="RtpAudioSession.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, without a copy or a queue. Frames
    /// are written on the session's media loop (the receive loop, or the playout loop with
    /// <see cref="JitterBuffer"/>) and are valid only during the call, so the sink must be quick and
    /// copy anything it keeps. When set, <see cref="RtpAudioSession.InboundAudio"/> is null.
    /// </summary>
    /// <remarks>
    /// <see cref="RtpAudioSession.InboundAudio"/> copies each frame into memory the reader
    /// owns, which allocates per frame; this sink is the allocation-free path.
    /// </remarks>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many RTP/RTCP datagrams that arrive before keying completes are kept and replayed.</summary>
    public int EarlyMediaCapacity { get; init; } = 64;

    /// <summary>
    /// Gets the mean interval between RTCP reports. Each interval is randomized between 0.5 and 1.5
    /// times this value, and the first report comes after half of one (RFC 3550 section 6.3).
    /// </summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the jitter buffer for inbound audio, or null to decode each packet as it arrives.
    /// </summary>
    /// <remarks>
    /// With a jitter buffer, packets are checked and buffered on arrival and decoded on a 10 ms
    /// playout loop: reordered packets play in order, a lost packet is recovered from forward error
    /// correction or concealed by the decoder, and a transmission gap plays the decoder's fading
    /// concealment (silence for a decoder without concealment). The first frame after the remote
    /// stream changes or restarts carries <see cref="AudioFrameFlags.Discontinuity"/>.
    /// </remarks>
    public RtpJitterBufferOptions? JitterBuffer { get; init; }

    /// <summary>
    /// Gets how outbound audio is paced, or null to send each frame as it is written.
    /// </summary>
    /// <remarks>
    /// With pacing, a frame written on time goes out at once; frames written ahead of time wait in a
    /// queue and go out one frame duration apart. When the queue runs dry for more than 30 ms, the next
    /// frame starts a new talkspurt: its RTP timestamp skips the pause and its marker bit is set
    /// (RFC 3551 section 4.1). <see cref="RtpAudioSession.OutboundAudio"/> is an
    /// <see cref="IClearableAudioSink"/> whose <see cref="IClearableAudioSink.ClearAsync"/> drops the queue.
    /// </remarks>
    public RtpPacingOptions? Pacing { get; init; }
}

/// <summary>
/// Runs one RTP audio session over a datagram path: demultiplexes keying (DTLS) from RTP and RTCP
/// (RFC 7983), runs the <see cref="IRtpKeying"/> on a keying-only view of the path, and connects
/// decoded inbound audio and encoded outbound audio to <see cref="IAudioSource"/> and
/// <see cref="IAudioSink"/>.
/// </summary>
/// <remarks>
/// <para>
/// One receive loop owns the path from the start. Media that arrives before keying has produced
/// packet protection, for example from a peer that finished first, is held and replayed. Keying
/// datagrams that arrive afterwards keep flowing to the keying view, so a DTLS provider that lingers
/// to answer a retransmitted final flight can do so without reading media.
/// </para>
/// <para>
/// One remote audio SSRC is decoded at a time; the inbound pump is created from the first RTP
/// packet's clear-text SSRC and payload type and recreated if either changes. Outbound frames must
/// match <see cref="IAudioSink.PreferredFormat"/> and a frame size the codec accepts (20 ms is
/// recommended).
/// </para>
/// <para>
/// With <see cref="RtpAudioSessionOptions.JitterBuffer"/>, inbound packets are buffered and played
/// out on a 10 ms media loop; with <see cref="RtpAudioSessionOptions.Pacing"/>, outbound frames
/// written ahead of real time are queued and sent one frame duration apart.
/// </para>
/// <para>
/// RTCP is multiplexed on the same path (RFC 5761). Inbound RTCP passes the keying's protection;
/// Sender Reports feed the reception statistics and report blocks about the local stream give
/// <see cref="RoundTripTime"/>. The session sends a protected SR (or RR before it has sent) with
/// SDES CNAME every <see cref="RtpAudioSessionOptions.RtcpInterval"/>.
/// </para>
/// </remarks>
public sealed class RtpAudioSession : IAsyncDisposable
{
    private const int ReceiveBufferBytes = 2048;
    private const int MaxDatagramBytes = 1500;

    private readonly RtpAudioSessionOptions options;
    private readonly KeyingView keyingView;
    private readonly CancellationTokenSource stop = new();
    private readonly Queue<byte[]> earlyMedia = new();
    private readonly object gate = new();
    private readonly object mediaGate = new();
    private const int SendQueueCapacity = 128;
    private static readonly TimeSpan PlayoutPeriod = TimeSpan.FromMilliseconds(10);

    private readonly BoundedAudioFramePipe? inbound;
    private readonly IAudioFrameViewSink? inboundSink;
    private readonly AudioFormat inboundFormat;
    private readonly PacketSlotPool packetSlots = new(SendQueueCapacity + 8);
    private readonly Channel<PacketSlot> sendQueue;
    private readonly QueueingPacketSink queueingSink;
    private readonly SemaphoreSlim pathChange = new(1, 1);
    private IDatagramPath path;
    private RtpAudioMediaMap mediaMap;
    private CancellationTokenSource receiveStop;
    private Task receiveLoop = Task.CompletedTask;
    private Task sendLoop = Task.CompletedTask;
    private Task rtcpLoop = Task.CompletedTask;
    private RtpAudioRtcp? rtcp;
    private long sentRtcpPackets;
    private IPacketProtectorFactory? protectors;
    private InboundStream? inboundStream;
    private OutboundAudioSink? outbound;
    private long receivedRtpPackets;
    private long droppedRtpPackets;
    private long receivedRtcpPackets;
    private RtpJitterBuffer? jitterBuffer;
    private PeriodicTimer? playoutTimer;
    private Task playoutLoop = Task.CompletedTask;
    private long countedLatePackets;
    private bool pendingDiscontinuity;

    private RtpAudioSession(RtpAudioSessionOptions options)
    {
        this.options = options;
        path = options.Path;
        mediaMap = options.MediaMap;
        receiveStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        keyingView = new KeyingView(() => Volatile.Read(ref path));

        // Packets dropped from a full queue go back to the pool, so the pool never runs dry.
        sendQueue = Channel.CreateBounded<PacketSlot>(
            new BoundedChannelOptions(SendQueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            packetSlots.Return);
        queueingSink = new QueueingPacketSink(sendQueue.Writer, packetSlots);
        if (options.MediaMap.CanReceive && TryGetDecodeFormat(options.MediaMap, out AudioFormat pcm))
        {
            inboundFormat = pcm;
            if (options.InboundAudioSink is { } direct)
            {
                inboundSink = direct;
            }
            else
            {
                inbound = new BoundedAudioFramePipe(pcm, options.InboundFrameCapacity);
                inboundSink = new CopyingFrameSink(inbound);
            }
        }
    }

    /// <summary>Gets decoded audio from the remote peer, or null when the session does not receive.</summary>
    public IAudioSource? InboundAudio => inbound;

    /// <summary>
    /// Gets the sink for audio to send, or null when the session does not send. With
    /// <see cref="RtpAudioSessionOptions.Pacing"/> it queues frames written ahead of real time,
    /// <see cref="IAudioSink.WriteAsync"/> waits while the queue is full, <see cref="IAudioSink.FlushAsync"/>
    /// waits until the queue is sent, and <see cref="IClearableAudioSink.ClearAsync"/> drops it; without
    /// pacing nothing is queued.
    /// </summary>
    public IClearableAudioSink? OutboundAudio => outbound;

    /// <summary>Gets the keying that protects the session, such as <c>DtlsSrtpKeying</c>, whose result says what it negotiated.</summary>
    public IRtpKeying Keying => options.Keying;

    /// <summary>Gets the path the session currently reads and sends on.</summary>
    public IDatagramPath Path => Volatile.Read(ref path);

    /// <summary>Gets the media map in force.</summary>
    public RtpAudioMediaMap MediaMap
    {
        get
        {
            lock (mediaGate)
            {
                return mediaMap;
            }
        }
    }

    /// <summary>Gets the number of RTP packets accepted by the inbound pump, counted on arrival.</summary>
    public long ReceivedRtpPackets => Interlocked.Read(ref receivedRtpPackets);

    /// <summary>
    /// Gets the number of RTP packets dropped: failed protection or format checks, inbound
    /// backpressure, and with a jitter buffer duplicates and packets that arrived after their playout time.
    /// </summary>
    public long DroppedRtpPackets => Interlocked.Read(ref droppedRtpPackets);

    /// <summary>
    /// Gets the jitter buffer's delay and counters, or null when
    /// <see cref="RtpAudioSessionOptions.JitterBuffer"/> is not set. Counters start afresh when the
    /// remote stream's RTP clock rate changes.
    /// </summary>
    public RtpJitterBufferStatistics? JitterBufferStatistics
    {
        get
        {
            if (options.JitterBuffer is not { } jitter)
            {
                return null;
            }

            lock (mediaGate)
            {
                return jitterBuffer?.Statistics ??
                    new RtpJitterBufferStatistics(jitter.InitialDelay, TimeSpan.Zero, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            }
        }
    }

    /// <summary>Gets the number of RTCP packets received and accepted.</summary>
    public long ReceivedRtcpPackets => Interlocked.Read(ref receivedRtcpPackets);

    /// <summary>Gets the number of RTCP packets that failed protection or parsing.</summary>
    public long RejectedRtcpPackets => rtcp?.RejectedPackets ?? 0;

    /// <summary>Gets the number of RTCP reports sent.</summary>
    public long SentRtcpPackets => Interlocked.Read(ref sentRtcpPackets);

    /// <summary>
    /// Gets the peer's latest RTCP reception report about the local stream (its view of loss,
    /// jitter, and the highest sequence received), or null before one arrives.
    /// </summary>
    public RtcpReceptionReportBlock? RemoteReceptionReport => rtcp?.RemoteReport;

    /// <summary>Gets the round-trip time from the peer's latest report about the local stream, or null before one.</summary>
    public TimeSpan? RoundTripTime => rtcp?.RoundTripTime;

    /// <summary>Starts the receive loop, runs the keying, and returns the running session.</summary>
    /// <exception cref="Exception">The keying failed; <see cref="IRtpKeying.EstablishAsync"/> says how.</exception>
    public static async ValueTask<RtpAudioSession> StartAsync(
        RtpAudioSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Path);
        ArgumentNullException.ThrowIfNull(options.Keying);
        ArgumentNullException.ThrowIfNull(options.MediaMap);
        ArgumentNullException.ThrowIfNull(options.Codecs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InboundFrameCapacity);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RtcpInterval, TimeSpan.Zero);
        options.JitterBuffer?.Validate();
        if (options.Pacing is { } pacing)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pacing.MaxQueuedDuration, TimeSpan.Zero, "options.Pacing.MaxQueuedDuration");
        }

        var session = new RtpAudioSession(options);
        session.receiveLoop = session.ReceiveLoopAsync(session.path, session.receiveStop.Token);
        IPacketProtectorFactory protection;
        try
        {
            protection = await options.Keying.EstablishAsync(session.keyingView, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        session.Activate(protection);
        return session;
    }

    /// <summary>Stops the loops and completes <see cref="InboundAudio"/>. The path is not disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (stop.IsCancellationRequested)
        {
            return;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        sendQueue.Writer.TryComplete();
        keyingView.Complete();

        // Disposing the timer ends the playout loop's wait; the loop takes no token so that its
        // wait stays allocation-free.
        playoutTimer?.Dispose();
        try
        {
            await Task.WhenAll(receiveLoop, sendLoop, rtcpLoop, playoutLoop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (inbound is not null)
        {
            // Completion lets a reader take what already arrived and then see the end; disposal
            // does not wait for that reader, which may never come back for the rest.
            _ = inbound.CompleteAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        receiveStop.Dispose();
        inboundStream?.Dispose();
        if (outbound is not null)
        {
            await outbound.DisposeAsync().ConfigureAwait(false);
        }

        stop.Dispose();
    }

    /// <summary>
    /// Moves the session to a new path, as after an ICE restart, without new keying: the DTLS
    /// association and SRTP keys carry on (RFC 8445 section 2.4).
    /// </summary>
    /// <param name="connect">
    /// Produces the new path, typically <c>factory.RestartAsync(...)</c> or <c>factory.ConnectAsync()</c>.
    /// The session keeps reading the old path while it runs; with the built-in ICE factories the
    /// connecting agent hands the old path the datagrams of the old pair, so media keeps flowing
    /// until the session switches to the new path.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the switch.</param>
    /// <returns>True when the session moved; false, with the old path still in use, when connecting failed.</returns>
    public async ValueTask<bool> ReplacePathAsync(
        Func<CancellationToken, ValueTask<IDatagramPath>> connect,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connect);
        await pathChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The old path keeps receiving while the new one connects: an ICE restart hands it the
            // datagrams of the old pair, so media is not interrupted.
            IDatagramPath old = Volatile.Read(ref path);
            IDatagramPath next;
            try
            {
                next = await connect(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                // Keep using the old path; it is still valid while its ICE consent holds.
                return false;
            }

            await receiveStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await receiveLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            receiveStop.Dispose();
            Volatile.Write(ref path, next);
            receiveStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            receiveLoop = ReceiveLoopAsync(next, receiveStop.Token);
            if (!ReferenceEquals(old, next))
            {
                // The old path shares the socket and does not own it; disposing stops its consent checks.
                await old.DisposeAsync().ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            pathChange.Release();
        }
    }

    /// <summary>
    /// Applies the media map of a renegotiated media generation. Payload maps are swapped in place,
    /// so SSRCs, sequence numbers, timestamps, and SRTP rollover counters carry on; packets of
    /// payload types the new map keeps are accepted throughout.
    /// </summary>
    /// <returns>
    /// False, leaving the session unchanged, when the new map no longer carries the sending
    /// payload type with the same codec; that needs a new session.
    /// </returns>
    public bool UpdateMediaMap(RtpAudioMediaMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        lock (mediaGate)
        {
            if (map.Version == mediaMap.Version)
            {
                mediaMap = map;
                return true;
            }

            if (outbound is { } sink &&
                (!map.FormatMap.TryGetFormat(sink.PayloadType, out RtpAudioFormatBinding sending) ||
                 !SameCodec(sending, sink.Binding)))
            {
                return false;
            }

            mediaMap = map;
            outbound?.UpdateFormatMap(map.FormatMap, map.CanSend);
            if (inboundStream is { } stream)
            {
                if (map.FormatMap.TryGetFormat(stream.PayloadType, out RtpAudioFormatBinding receiving) &&
                    SameCodec(receiving, stream.Binding))
                {
                    stream.Pump.UpdateFormatMap(map.FormatMap);
                }
                else
                {
                    inboundStream.Dispose();
                    inboundStream = null;
                    jitterBuffer?.Reset();
                }
            }

            return true;
        }
    }

    private static bool SameCodec(in RtpAudioFormatBinding left, in RtpAudioFormatBinding right)
    {
        return left.EncodedFormat.Encoding == right.EncodedFormat.Encoding &&
            left.EncodedFormat.SampleRate == right.EncodedFormat.SampleRate &&
            left.EncodedFormat.ChannelCount == right.EncodedFormat.ChannelCount &&
            (left.EncodedFormat.RtpClockRate ?? left.EncodedFormat.SampleRate) ==
                (right.EncodedFormat.RtpClockRate ?? right.EncodedFormat.SampleRate);
    }

    private void Activate(IPacketProtectorFactory context)
    {
        if (mediaMap.CanSend &&
            TryCreateOutbound(context, out OutboundAudioSink? sink))
        {
            outbound = sink;
            sendLoop = SendLoopAsync(stop.Token);
        }

        if (options.JitterBuffer is not null && inboundSink is not null)
        {
            playoutTimer = new PeriodicTimer(PlayoutPeriod);
            playoutLoop = PlayoutLoopAsync(playoutTimer);
        }

        uint localSsrc = outbound?.Ssrc ?? options.LocalSsrc ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        rtcp = new RtpAudioRtcp(context, localSsrc);
        rtcpLoop = RtcpLoopAsync(rtcp, stop.Token);

        // Holding the media lock while keys appear and early media replays keeps packet order:
        // the receive loop waits here before handling anything newer.
        lock (mediaGate)
        {
            byte[][] replay;
            lock (gate)
            {
                protectors = context;
                replay = [.. earlyMedia];
                earlyMedia.Clear();
            }

            foreach (byte[] datagram in replay)
            {
                HandleMediaLocked(datagram, datagram.Length);
            }
        }
    }

    private async Task ReceiveLoopAsync(IDatagramPath source, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[ReceiveBufferBytes];
        while (!cancellationToken.IsCancellationRequested)
        {
            DatagramReceiveResult result;
            try
            {
                result = await source.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                break;
            }

            if (!result.HasDatagram)
            {
                break;
            }

            switch (result.Hint)
            {
                case DatagramProtocolHint.Dtls:
                    keyingView.Deliver(buffer.AsSpan(0, result.BytesWritten));
                    break;
                case DatagramProtocolHint.SrtpOrSrtcp:
                    bool keyed;
                    lock (gate)
                    {
                        keyed = protectors is not null;
                        if (!keyed && earlyMedia.Count < options.EarlyMediaCapacity)
                        {
                            earlyMedia.Enqueue(buffer.AsSpan(0, result.BytesWritten).ToArray());
                        }
                    }

                    if (keyed)
                    {
                        HandleMedia(buffer, result.BytesWritten);
                    }

                    break;
            }
        }

        keyingView.Complete();
    }

    private void HandleMedia(byte[] datagram, int length)
    {
        lock (mediaGate)
        {
            HandleMediaLocked(datagram, length);
        }
    }

    private void HandleMediaLocked(byte[] datagram, int length)
    {
        if (length < 12)
        {
            return;
        }

        // RFC 5761 section 4: with rtcp-mux, payload types 64-95 in the second byte are RTCP.
        int marker = datagram[1] & 0x7F;
        if (marker is >= 64 and <= 95)
        {
            if (rtcp?.HandleSrtcp(datagram, length) == true)
            {
                Interlocked.Increment(ref receivedRtcpPackets);
            }

            return;
        }

        if (inboundSink is null || !mediaMap.CanReceive)
        {
            return;
        }

        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8, 4));
        byte payloadType = (byte)marker;
        InboundStream? stream = GetInboundStream(ssrc, payloadType);
        if (stream is null)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            return;
        }

        if (jitterBuffer is { } buffer)
        {
            BufferPacketLocked(stream, buffer, datagram, length);
            return;
        }

        // The RTP header stays in the clear under SRTP; read it before the pump unprotects in place.
        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2, 2));
        uint rtpTimestamp = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4, 4));
        RtpAudioInboundStatus status = stream.Pump.ProcessPacket(datagram, length);
        if (status == RtpAudioInboundStatus.Success)
        {
            Interlocked.Increment(ref receivedRtpPackets);
            EncodedAudioFormat format = stream.Binding.EncodedFormat;
            rtcp?.OnRtpReceived(ssrc, sequenceNumber, rtpTimestamp, format.RtpClockRate ?? format.SampleRate);
        }
        else
        {
            Interlocked.Increment(ref droppedRtpPackets);
        }
    }

    /// <summary>
    /// Checks one packet on arrival (unprotect, parse, payload type), so replay and rollover state
    /// stay in arrival order and forged packets are never buffered, then copies it into the jitter buffer.
    /// </summary>
    private void BufferPacketLocked(InboundStream stream, RtpJitterBuffer buffer, byte[] datagram, int length)
    {
        RtpAudioInboundStatus status = stream.Pump.TryAccept(
            datagram,
            length,
            out RtpHeader header,
            out ReadOnlySpan<byte> payload,
            out RtpAudioFormatBinding binding);
        if (status != RtpAudioInboundStatus.Success)
        {
            Interlocked.Increment(ref droppedRtpPackets);
            return;
        }

        Interlocked.Increment(ref receivedRtpPackets);
        stream.Binding = binding;
        EncodedAudioFormat format = binding.EncodedFormat;
        rtcp?.OnRtpReceived(header.Ssrc, header.SequenceNumber, header.Timestamp, format.RtpClockRate ?? format.SampleRate);
        RtpJitterBufferInsertResult result = buffer.Insert(header, payload, Stopwatch.GetTimestamp());
        if (result == RtpJitterBufferInsertResult.Duplicate)
        {
            Interlocked.Increment(ref droppedRtpPackets);
        }

        CountLatePacketsLocked(buffer);
    }

    private async Task PlayoutLoopAsync(PeriodicTimer timer)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            lock (mediaGate)
            {
                PlayOutLocked(Stopwatch.GetTimestamp());
            }
        }
    }

    /// <summary>Decodes every playout step that is due into the inbound sink.</summary>
    private void PlayOutLocked(long now)
    {
        if (jitterBuffer is not { } buffer || inboundStream is not { } stream)
        {
            return;
        }

        RtpAudioInboundPump pump = stream.Pump;
        RtpAudioFormatBinding binding = stream.Binding;
        while (buffer.TryDequeue(now, out RtpPlayoutItem item))
        {
            TimeSpan duration = TimeSpan.FromTicks(item.DurationUnits * TimeSpan.TicksPerSecond / buffer.ClockRate);
            if (item.Kind == RtpPlayoutKind.Discard)
            {
                // Decoded so the decoder's state follows the stream; nothing is played for it.
                _ = pump.DecodeDiscarded(item.Payload, item.Header, binding, duration);
                continue;
            }

            AudioFrameFlags flags = item.IsDiscontinuity || pendingDiscontinuity ? AudioFrameFlags.Discontinuity : AudioFrameFlags.None;
            pendingDiscontinuity = false;
            switch (item.Kind)
            {
                case RtpPlayoutKind.Packet:
                    if (pump.Decode(item.Payload, item.Header, binding, duration, flags) != RtpAudioInboundStatus.Success)
                    {
                        Interlocked.Increment(ref droppedRtpPackets);
                    }

                    break;
                case RtpPlayoutKind.Loss:
                    if (pump.Conceal(binding, duration, item.NextPayload, flags, out bool recovered) == RtpAudioInboundStatus.Success && recovered)
                    {
                        buffer.ReportFecRecovered();
                    }

                    break;
                default:
                    _ = pump.PlayGap(binding, duration, flags);
                    break;
            }
        }

        CountLatePacketsLocked(buffer);
    }

    /// <summary>Adds the packets the jitter buffer dropped as late since the last count to <see cref="DroppedRtpPackets"/>.</summary>
    private void CountLatePacketsLocked(RtpJitterBuffer buffer)
    {
        long late = buffer.Statistics.LatePackets;
        if (late != countedLatePackets)
        {
            Interlocked.Add(ref droppedRtpPackets, late - countedLatePackets);
            countedLatePackets = late;
        }
    }

    /// <summary>
    /// Readies the jitter buffer for a new remote stream: the same buffer reset when the clock rate
    /// stays, so the next frame is marked as a discontinuity, or a new buffer for a new clock rate.
    /// </summary>
    private void PrepareJitterBufferLocked(in RtpAudioFormatBinding binding)
    {
        if (options.JitterBuffer is not { } jitter)
        {
            return;
        }

        int clockRate = binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;
        if (jitterBuffer is { } current && current.ClockRate == clockRate)
        {
            current.Reset();
            return;
        }

        if (jitterBuffer is { } previous)
        {
            CountLatePacketsLocked(previous);
            pendingDiscontinuity = previous.Statistics.PlayedPackets > 0;
        }

        jitterBuffer = new RtpJitterBuffer(jitter, clockRate, ReceiveBufferBytes);
        countedLatePackets = 0;
    }

    private InboundStream? GetInboundStream(uint ssrc, byte payloadType)
    {
        if (inboundStream is { } current && current.Ssrc == ssrc && current.PayloadType == payloadType)
        {
            return current;
        }

        if (inboundStream is not null)
        {
            inboundStream.Dispose();
            inboundStream = null;
            jitterBuffer?.Reset();
        }

        if (protectors is null ||
            !mediaMap.FormatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding) ||
            !options.Codecs.TryCreateDecoder(binding.EncodedFormat, out IAudioDecoder decoder))
        {
            return null;
        }

        if (decoder is not IRealtimeAudioDecoder realtime ||
            decoder.OutputFormat.SampleRate != inboundFormat.SampleRate ||
            decoder.OutputFormat.ChannelCount != inboundFormat.ChannelCount)
        {
            _ = decoder.DisposeAsync();
            return null;
        }

        var pump = new RtpAudioInboundPump(
            protectors.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, ssrc),
            mediaMap.FormatMap,
            realtime,
            inboundSink!);
        inboundStream = new InboundStream(ssrc, payloadType, binding, pump, decoder);
        PrepareJitterBufferLocked(binding);
        return inboundStream;
    }

    private bool TryCreateOutbound(IPacketProtectorFactory context, out OutboundAudioSink? sink)
    {
        sink = null;
        RtpAudioFormatMap map = mediaMap.FormatMap;
        byte payloadType = options.SendPayloadType ?? mediaMap.NegotiatedMedia.PayloadTypes.Span[0];
        if (!map.TryGetFormat(payloadType, out RtpAudioFormatBinding binding))
        {
            return false;
        }

        var pcm = new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = binding.EncodedFormat.SampleRate,
            ChannelCount = binding.EncodedFormat.ChannelCount
        };
        if (!options.Codecs.TryCreateEncoder(pcm, binding.EncodedFormat, out IAudioEncoder encoder) ||
            encoder is not IRealtimeAudioEncoder realtime)
        {
            return false;
        }

        uint ssrc = options.LocalSsrc ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        var pump = new RtpAudioOutboundPump(
            realtime,
            map,
            context.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, ssrc),
            queueingSink,
            ssrc,
            payloadType,
            sequence,
            timestamp);
        sink = new OutboundAudioSink(pcm, pump, encoder, payloadType, binding, options.Pacing);
        return true;
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // No token here: the channel reuses one waiter only for an uncancelable wait, and
            // disposal completes the channel, which ends the wait.
            ChannelReader<PacketSlot> reader = sendQueue.Reader;
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (reader.TryRead(out PacketSlot? slot))
                {
                    try
                    {
                        await Volatile.Read(ref path).SendAsync(slot.Buffer.AsMemory(0, slot.Length), cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        // ICE consent expired; the path refuses to send.
                        return;
                    }
                    finally
                    {
                        packetSlots.Return(slot);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RtcpLoopAsync(RtpAudioRtcp reports, CancellationToken cancellationToken)
    {
        TimeSpan interval = options.RtcpInterval;

        // One timer whose period changes each round, rather than a new delay per report.
        using var timer = new PeriodicTimer(Randomized(interval / 2));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                RtpSenderStatistics? sender = null;
                TimeSpan sinceLastSent = TimeSpan.Zero;
                if (outbound is { } sink && sink.TryGetSenderStatistics(out RtpSenderStatistics statistics, out sinceLastSent))
                {
                    sender = statistics;
                }

                if (queueingSink.TryWriteReport(reports, sender, sinceLastSent))
                {
                    Interlocked.Increment(ref sentRtcpPackets);
                }

                timer.Period = Randomized(interval);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static TimeSpan Randomized(TimeSpan interval) =>
        interval * (0.5 + Random.Shared.NextDouble());

    private static bool TryGetDecodeFormat(RtpAudioMediaMap map, out AudioFormat format)
    {
        format = default;
        ReadOnlySpan<byte> payloadTypes = map.NegotiatedMedia.PayloadTypes.Span;
        if (payloadTypes.IsEmpty || !map.FormatMap.TryGetFormat(payloadTypes[0], out RtpAudioFormatBinding binding))
        {
            return false;
        }

        format = new AudioFormat
        {
            SampleFormat = AudioSampleFormat.Pcm16,
            SampleRate = binding.EncodedFormat.SampleRate,
            ChannelCount = binding.EncodedFormat.ChannelCount
        };
        return true;
    }

    private sealed class InboundStream(
        uint ssrc,
        byte payloadType,
        RtpAudioFormatBinding binding,
        RtpAudioInboundPump pump,
        IAudioDecoder decoder) : IDisposable
    {
        public uint Ssrc { get; } = ssrc;

        public byte PayloadType { get; } = payloadType;

        /// <summary>Gets or sets the binding of the latest accepted packet.</summary>
        public RtpAudioFormatBinding Binding { get; set; } = binding;

        public RtpAudioInboundPump Pump { get; } = pump;

        public void Dispose() => _ = decoder.DisposeAsync();
    }

    /// <summary>Copies decoded views out of the decoder's scratch buffer into the inbound pipe.</summary>
    private sealed class CopyingFrameSink(BoundedAudioFramePipe pipe) : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame)
        {
            return pipe.TryWrite(new AudioFrame
            {
                Data = frame.Data.ToArray(),
                Format = frame.Format,
                SamplesPerChannel = frame.SamplesPerChannel,
                RecoveryKind = frame.RecoveryKind,
                Flags = frame.Flags,
                ObservedAt = DateTimeOffset.UtcNow
            });
        }
    }

    /// <summary>Copies protected packets into pooled slots for the send loop.</summary>
    private sealed class QueueingPacketSink(ChannelWriter<PacketSlot> writer, PacketSlotPool pool) : IProtectedRtpPacketSink
    {
        public bool TryWrite(ReadOnlySpan<byte> packet)
        {
            if (packet.Length > MaxDatagramBytes)
            {
                return false;
            }

            PacketSlot slot = pool.Rent();
            packet.CopyTo(slot.Buffer);
            slot.Length = packet.Length;
            if (writer.TryWrite(slot))
            {
                return true;
            }

            pool.Return(slot);
            return false;
        }

        /// <summary>Builds a protected RTCP report straight into a pooled slot and queues it.</summary>
        public bool TryWriteReport(RtpAudioRtcp reports, RtpSenderStatistics? sender, TimeSpan sinceLastSent)
        {
            PacketSlot slot = pool.Rent();
            if (reports.TryBuildReport(sender, sinceLastSent, slot.Buffer, out int length))
            {
                slot.Length = length;
                if (writer.TryWrite(slot))
                {
                    return true;
                }
            }

            pool.Return(slot);
            return false;
        }
    }

    private sealed class PacketSlot
    {
        public byte[] Buffer { get; } = new byte[MaxDatagramBytes];

        public int Length { get; set; }
    }

    /// <summary>
    /// Preallocated packet buffers. The queue holds at most its capacity and the send loop one
    /// more, so a pool a little larger than the queue is never empty; if it ever is, it grows.
    /// </summary>
    private sealed class PacketSlotPool
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<PacketSlot> free = new();

        public PacketSlotPool(int size)
        {
            for (int i = 0; i < size; i++)
            {
                free.Enqueue(new PacketSlot());
            }
        }

        public PacketSlot Rent() => free.TryDequeue(out PacketSlot? slot) ? slot : new PacketSlot();

        public void Return(PacketSlot slot) => free.Enqueue(slot);
    }

    /// <summary>
    /// Encodes, packetizes, and protects frames written by the application. Without pacing each frame
    /// is sent as it is written. With pacing, encoded access units wait in a queue of reused slots and
    /// the pacer stamps, protects, and sends them one frame duration apart.
    /// </summary>
    private sealed class OutboundAudioSink : IClearableAudioSink
    {
        private static readonly long DueToleranceTicks = StopwatchTicks(TimeSpan.FromMilliseconds(1));
        private static readonly long CatchUpTicks = StopwatchTicks(TimeSpan.FromMilliseconds(60));
        private static readonly long IdleTicks = StopwatchTicks(TimeSpan.FromMilliseconds(30));
        private static readonly TimeSpan PacerPeriod = TimeSpan.FromMilliseconds(10);

        private readonly AudioFormat format;
        private readonly RtpAudioOutboundPump pump;
        private readonly IAudioEncoder encoder;
        private readonly byte[] scratch = new byte[MaxDatagramBytes];
        private readonly object gate = new();
        private long lastSentTimestamp;
        private bool disposed;
        private bool completed;
        private bool sending = true;

        // Pacing state, all under the gate.
        private readonly bool paced;
        private readonly int clockRate;
        private readonly long maxQueuedUnits;
        private readonly EncodeQueueSink enqueue;
        private readonly PeriodicTimer? pacerTimer;
        private readonly Task pacerLoop = Task.CompletedTask;
        private QueuedUnit[] queue = [];
        private int queueHead;
        private int queueCount;
        private long queuedUnits;
        private bool idle = true;
        private bool hasSent;
        private long nextDue;
        private TaskCompletionSource? progress;

        public OutboundAudioSink(
            AudioFormat format,
            RtpAudioOutboundPump pump,
            IAudioEncoder encoder,
            byte payloadType,
            RtpAudioFormatBinding binding,
            RtpPacingOptions? pacing)
        {
            this.format = format;
            this.pump = pump;
            this.encoder = encoder;
            PayloadType = payloadType;
            Binding = binding;
            clockRate = binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;
            enqueue = new EncodeQueueSink(this);
            if (pacing is not null)
            {
                paced = true;
                maxQueuedUnits = (long)Math.Round(pacing.MaxQueuedDuration.TotalSeconds * clockRate);
                pacerTimer = new PeriodicTimer(PacerPeriod);
                pacerLoop = PacerLoopAsync(pacerTimer);
            }
        }

        private enum WriteResult
        {
            Accepted,
            Full,
            Rejected
        }

        public byte PayloadType { get; }

        public RtpAudioFormatBinding Binding { get; }

        public uint Ssrc => pump.Ssrc;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public TimeSpan QueuedDuration
        {
            get
            {
                lock (gate)
                {
                    return TimeSpan.FromTicks(queuedUnits * TimeSpan.TicksPerSecond / clockRate);
                }
            }
        }

        public bool TryGetSenderStatistics(out RtpSenderStatistics statistics, out TimeSpan sinceLastSent)
        {
            lock (gate)
            {
                sinceLastSent = Stopwatch.GetElapsedTime(lastSentTimestamp);
                return pump.TryGetSenderStatistics(out statistics);
            }
        }

        public void UpdateFormatMap(IRtpAudioFormatMap map, bool canSend)
        {
            lock (gate)
            {
                pump.UpdateFormatMap(map);
                sending = canSend;
            }
        }

        public bool TryWrite(in AudioFrame frame)
        {
            lock (gate)
            {
                return TryWriteLocked(frame) == WriteResult.Accepted;
            }
        }

        public async ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (true)
            {
                Task wait;
                lock (gate)
                {
                    WriteResult result = TryWriteLocked(frame);
                    if (result == WriteResult.Accepted)
                    {
                        return;
                    }

                    if (result == WriteResult.Rejected)
                    {
                        throw disposed || completed
                            ? new InvalidOperationException("The outbound audio cannot be written because the sink is completed or disposed.")
                            : new InvalidOperationException("The outbound audio frame could not be encoded and sent; check its format and frame size.");
                    }

                    // The pacing queue is full: wait until the pacer sends something.
                    wait = WaitForProgressLocked();
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                Task wait;
                lock (gate)
                {
                    if (queueCount == 0 || disposed)
                    {
                        return;
                    }

                    wait = WaitForProgressLocked();
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                completed = true;
            }

            return FlushAsync(cancellationToken);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                ClearQueueLocked();

                // What follows is a new talkspurt: marker bit set, timestamp moved past the pause.
                idle = true;
                SignalProgressLocked();
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            lock (gate)
            {
                disposed = true;
                ClearQueueLocked();
                SignalProgressLocked();
            }

            if (pacerTimer is not null)
            {
                pacerTimer.Dispose();
                await pacerLoop.ConfigureAwait(false);
            }

            await encoder.DisposeAsync().ConfigureAwait(false);
        }

        private WriteResult TryWriteLocked(in AudioFrame frame)
        {
            if (disposed || completed)
            {
                return WriteResult.Rejected;
            }

            if (!sending)
            {
                // The renegotiated direction does not send; drop quietly rather than fail the caller.
                return WriteResult.Accepted;
            }

            var view = new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel);
            if (!paced)
            {
                if (pump.ProcessFrame(view, scratch) != RtpAudioOutboundStatus.Success)
                {
                    return WriteResult.Rejected;
                }

                lastSentTimestamp = Stopwatch.GetTimestamp();
                return WriteResult.Accepted;
            }

            if (frame.Format.SampleRate <= 0)
            {
                return WriteResult.Rejected;
            }

            // A frame always fits an empty queue, so one longer than the bound still goes out.
            long frameUnits = (long)Math.Round((double)frame.SamplesPerChannel * clockRate / frame.Format.SampleRate);
            if (queueCount > 0 && queuedUnits + frameUnits > maxQueuedUnits)
            {
                return WriteResult.Full;
            }

            long now = Stopwatch.GetTimestamp();
            bool wasEmpty = queueCount == 0;
            if (pump.Encode(view, enqueue) != RtpAudioOutboundStatus.Success)
            {
                return WriteResult.Rejected;
            }

            // The fast path: a frame written on time is sent now, on the caller's thread. With
            // nothing queued ahead of it, a frame up to three quarters of its duration early is
            // a real-time producer slightly ahead of the schedule: it is sent now and the schedule
            // moves to it, rather than waiting for the pacer's next tick.
            SendDueLocked(now, inline: wasEmpty);
            return WriteResult.Accepted;
        }

        private async Task PacerLoopAsync(PeriodicTimer timer)
        {
            // No token: disposing the timer ends the wait, which keeps the wait allocation-free.
            TimeSpan period = PacerPeriod;
            while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                TimeSpan next;
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    long now = Stopwatch.GetTimestamp();
                    SendDueLocked(now, inline: false);

                    // Aim the next tick at the next frame's slot, so frames leave on time rather
                    // than on a fixed 10 ms grid that would round each one to the following tick.
                    next = queueCount == 0
                        ? PacerPeriod
                        : TimeSpan.FromTicks(Math.Clamp(
                            (nextDue - now) * TimeSpan.TicksPerSecond / Stopwatch.Frequency,
                            TimeSpan.TicksPerMillisecond,
                            PacerPeriod.Ticks));
                }

                if (next != period)
                {
                    timer.Period = next;
                    period = next;
                }
            }
        }

        /// <summary>
        /// Sends every queued access unit that is due at <paramref name="now"/>; with
        /// <paramref name="inline"/>, the first may be up to three quarters of its duration early,
        /// and the schedule moves to it.
        /// </summary>
        private void SendDueLocked(long now, bool inline)
        {
            if (queueCount == 0 && !idle && now - nextDue > IdleTicks)
            {
                // The producer stopped: the next frame begins a new talkspurt.
                idle = true;
            }

            bool progressed = false;
            while (queueCount > 0)
            {
                bool marker = false;
                uint jump = 0;
                if (idle)
                {
                    if (hasSent && now > nextDue)
                    {
                        // RFC 3551 section 4.1: the timestamp carries the pause, so the receiver plays it as silence.
                        jump = (uint)Math.Min(uint.MaxValue / 2, Math.Round((double)(now - nextDue) * clockRate / Stopwatch.Frequency));
                    }

                    marker = true;
                    idle = false;
                    nextDue = now;
                }
                else if (now < nextDue - DueToleranceTicks)
                {
                    if (!inline || now < nextDue - (queue[queueHead].Units * Stopwatch.Frequency * 3 / (4L * clockRate)))
                    {
                        break;
                    }

                    nextDue = now;
                }
                else if (now - nextDue > CatchUpTicks)
                {
                    // Too far behind to catch up without a burst: move the schedule up instead.
                    nextDue = now;
                }

                QueuedUnit unit = queue[queueHead];
                queueHead = (queueHead + 1) % queue.Length;
                queueCount--;
                queuedUnits -= unit.Units;
                if (pump.WritePayload(unit.Data.AsSpan(0, unit.Length), unit.Units, marker, jump, scratch) == RtpAudioOutboundStatus.Success)
                {
                    // The packet's RTP timestamp belongs to its slot in the schedule, not to the
                    // timer tick that sent it, so Sender Reports extrapolate from the schedule.
                    lastSentTimestamp = nextDue;
                    hasSent = true;
                }

                nextDue += unit.Units * Stopwatch.Frequency / clockRate;
                progressed = true;
                inline = false;
            }

            if (progressed)
            {
                SignalProgressLocked();
            }
        }

        /// <summary>Copies one encoded access unit into the next queue slot, growing the slots when they are all in use.</summary>
        private bool EnqueueLocked(in EncodedAudioFrameView frame)
        {
            if (frame.Data.Length > MaxDatagramBytes ||
                !RtpAudioOutboundPump.TryGetTimestampUnits(frame.Duration, Binding.EncodedFormat, out uint units))
            {
                return false;
            }

            if (queueCount == queue.Length)
            {
                GrowQueueLocked();
            }

            QueuedUnit unit = queue[(queueHead + queueCount) % queue.Length];
            frame.Data.CopyTo(unit.Data);
            unit.Length = frame.Data.Length;
            unit.Units = units;
            queueCount++;
            queuedUnits += units;
            return true;
        }

        private void GrowQueueLocked()
        {
            var grown = new QueuedUnit[Math.Max(16, queue.Length * 2)];
            for (int i = 0; i < queueCount; i++)
            {
                grown[i] = queue[(queueHead + i) % queue.Length];
            }

            for (int i = queueCount; i < grown.Length; i++)
            {
                grown[i] = new QueuedUnit();
            }

            queue = grown;
            queueHead = 0;
        }

        private void ClearQueueLocked()
        {
            queueHead = 0;
            queueCount = 0;
            queuedUnits = 0;
        }

        private Task WaitForProgressLocked() =>
            (progress ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        private void SignalProgressLocked()
        {
            if (progress is { } waiting)
            {
                progress = null;
                waiting.TrySetResult();
            }
        }

        private static long StopwatchTicks(TimeSpan duration) =>
            (long)(duration.TotalSeconds * Stopwatch.Frequency);

        /// <summary>One encoded access unit waiting to be sent, in a reused buffer.</summary>
        private sealed class QueuedUnit
        {
            public byte[] Data { get; } = new byte[MaxDatagramBytes];

            public int Length { get; set; }

            public uint Units { get; set; }
        }

        /// <summary>Receives the encoder's access units into the pacing queue.</summary>
        private sealed class EncodeQueueSink(OutboundAudioSink owner) : IEncodedAudioFrameViewSink
        {
            public bool TryWrite(in EncodedAudioFrameView frame) => owner.EnqueueLocked(frame);
        }
    }

    /// <summary>
    /// A keying-only view of the path: it receives only DTLS-class datagrams (RFC 7983). Reads come
    /// from the session's receive loop; sends go straight to the path.
    /// </summary>
    private sealed class KeyingView(Func<IDatagramPath> currentPath) : IDatagramPath
    {
        private readonly Channel<byte[]> datagrams = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public IPEndPoint LocalEndPoint => currentPath().LocalEndPoint;

        public IPEndPoint RemoteEndPoint => currentPath().RemoteEndPoint;

        public PathState State => currentPath().State;

        public void Deliver(ReadOnlySpan<byte> datagram) => datagrams.Writer.TryWrite(datagram.ToArray());

        public void Complete() => datagrams.Writer.TryComplete();

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            currentPath().ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (!await datagrams.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ||
                !datagrams.Reader.TryRead(out byte[]? datagram))
            {
                return new DatagramReceiveResult { HasDatagram = false };
            }

            int length = Math.Min(datagram.Length, destination.Length);
            datagram.AsSpan(0, length).CopyTo(destination.Span);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = length,
                LocalEndPoint = currentPath().LocalEndPoint,
                RemoteEndPoint = currentPath().RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolHint.Dtls
            };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            currentPath().SendAsync(payload, cancellationToken);

        // The session owns the real path; the keying must not dispose it.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
