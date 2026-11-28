#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtcp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.WebRTC;

/// <summary>
/// Configures <see cref="WebRtcAudioMediaSession"/>.
/// </summary>
public sealed class WebRtcAudioMediaSessionOptions
{
    /// <summary>Gets the ICE-selected path. The session owns reading it from start to dispose.</summary>
    public required IDatagramPath Path { get; init; }

    /// <summary>Gets the DTLS-SRTP handshake provider.</summary>
    public required ISecureHandshake SecureHandshake { get; init; }

    /// <summary>Gets the local DTLS certificate (its fingerprint is in the local SDP).</summary>
    public required LocalCertificate LocalCertificate { get; init; }

    /// <summary>Gets the handshake options: the DTLS role from SDP setup and the SRTP profiles.</summary>
    public required SecureHandshakeOptions HandshakeOptions { get; init; }

    /// <summary>Gets the SRTP key schedule.</summary>
    public required ISrtpKeySchedule KeySchedule { get; init; }

    /// <summary>Gets the SRTP packet protector provider.</summary>
    public required IWebRtcAudioPacketProtectorFactoryProvider PacketProtectorFactoryProvider { get; init; }

    /// <summary>Gets the peer identity verifier for the remote SDP fingerprint.</summary>
    public IPeerIdentityVerifier? PeerIdentityVerifier { get; init; }

    /// <summary>Gets the remote SDP fingerprint the DTLS peer must match.</summary>
    public ExpectedPeerIdentity? ExpectedPeerIdentity { get; init; }

    /// <summary>Gets the negotiated audio media map of the current media generation.</summary>
    public required WebRtcAudioMediaMap MediaMap { get; init; }

    /// <summary>Gets the codec factory that creates decoders and encoders for negotiated formats.</summary>
    public required IAudioCodecFactory CodecFactory { get; init; }

    /// <summary>Gets the payload type to send, or null for the first negotiated payload type.</summary>
    public byte? SendPayloadType { get; init; }

    /// <summary>Gets the local RTP SSRC, or null for a random one.</summary>
    public uint? LocalSsrc { get; init; }

    /// <summary>Gets how many decoded frames <see cref="WebRtcAudioMediaSession.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, without a copy or a queue. Frames
    /// are written on the session's receive loop and are valid only during the call, so the sink
    /// must be quick and copy anything it keeps. When set, <see cref="WebRtcAudioMediaSession.InboundAudio"/>
    /// is null.
    /// </summary>
    /// <remarks>
    /// <see cref="WebRtcAudioMediaSession.InboundAudio"/> copies each frame into memory the reader
    /// owns, which allocates per frame; this sink is the allocation-free path.
    /// </remarks>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many SRTP/SRTCP datagrams that arrive before keys exist are kept and replayed.</summary>
    public int EarlyMediaCapacity { get; init; } = 64;

    /// <summary>
    /// Gets the mean interval between RTCP reports. Each interval is randomized between 0.5 and 1.5
    /// times this value, and the first report comes after half of one (RFC 3550 section 6.3).
    /// </summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Runs one WebRTC audio media session over an ICE-selected path: demultiplexes DTLS, SRTP, and
/// SRTCP (RFC 7983), runs the DTLS-SRTP handshake on a DTLS-only view of the path, and connects
/// decoded inbound audio and encoded outbound audio to <see cref="IAudioSource"/> and
/// <see cref="IAudioSink"/>.
/// </summary>
/// <remarks>
/// <para>
/// One receive loop owns the path from the start. SRTP that arrives before the handshake has
/// produced keys, for example from a peer that finished first, is held and replayed. DTLS that
/// arrives after the handshake keeps flowing to the DTLS view, so a provider that lingers to answer
/// a retransmitted final flight can do so without reading media.
/// </para>
/// <para>
/// One remote audio SSRC is decoded at a time; the inbound pump is created from the first RTP
/// packet's clear-text SSRC and payload type and recreated if either changes. Outbound frames must
/// match <see cref="IAudioSink.PreferredFormat"/> and a frame size the codec accepts (20 ms for
/// Opus).
/// </para>
/// <para>
/// RTCP is multiplexed on the same path (RFC 5761). Inbound SRTCP is authenticated; Sender Reports
/// feed the reception statistics and report blocks about the local stream give
/// <see cref="RoundTripTime"/>. The session sends a protected SR (or RR before it has sent) with
/// SDES CNAME every <see cref="WebRtcAudioMediaSessionOptions.RtcpInterval"/>.
/// </para>
/// </remarks>
public sealed class WebRtcAudioMediaSession : IAsyncDisposable
{
    private const int ReceiveBufferBytes = 2048;
    private const int MaxDatagramBytes = 1500;

    private readonly WebRtcAudioMediaSessionOptions options;
    private readonly DtlsView dtls;
    private readonly CancellationTokenSource stop = new();
    private readonly Queue<byte[]> earlyMedia = new();
    private readonly object gate = new();
    private readonly object mediaGate = new();
    private const int SendQueueCapacity = 128;

    private readonly BoundedAudioFramePipe? inbound;
    private readonly IAudioFrameViewSink? inboundSink;
    private readonly AudioFormat inboundFormat;
    private readonly PacketSlotPool packetSlots = new(SendQueueCapacity + 8);
    private readonly Channel<PacketSlot> sendQueue;
    private readonly QueueingPacketSink queueingSink;
    private readonly SemaphoreSlim pathChange = new(1, 1);
    private IDatagramPath path;
    private WebRtcAudioMediaMap mediaMap;
    private CancellationTokenSource receiveStop;
    private Task receiveLoop = Task.CompletedTask;
    private Task sendLoop = Task.CompletedTask;
    private Task rtcpLoop = Task.CompletedTask;
    private WebRtcAudioRtcp? rtcp;
    private long sentRtcpPackets;
    private WebRtcAudioSecurityContext? security;
    private InboundStream? inboundStream;
    private OutboundAudioSink? outbound;
    private long receivedRtpPackets;
    private long droppedRtpPackets;
    private long receivedRtcpPackets;

    private WebRtcAudioMediaSession(WebRtcAudioMediaSessionOptions options)
    {
        this.options = options;
        path = options.Path;
        mediaMap = options.MediaMap;
        receiveStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        dtls = new DtlsView(() => Volatile.Read(ref path));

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

    /// <summary>Gets the sink for audio to send, or null when the session does not send.</summary>
    public IAudioSink? OutboundAudio => outbound;

    /// <summary>Gets the path the session currently reads and sends on.</summary>
    public IDatagramPath Path => Volatile.Read(ref path);

    /// <summary>Gets the media map in force.</summary>
    public WebRtcAudioMediaMap MediaMap
    {
        get
        {
            lock (mediaGate)
            {
                return mediaMap;
            }
        }
    }

    /// <summary>Gets the DTLS-SRTP security context.</summary>
    public WebRtcAudioSecurityContext Security => security ?? throw new InvalidOperationException("The session has not started.");

    /// <summary>Gets the number of SRTP packets accepted by the inbound pump.</summary>
    public long ReceivedRtpPackets => Interlocked.Read(ref receivedRtpPackets);

    /// <summary>Gets the number of SRTP packets dropped (authentication, format, or backpressure).</summary>
    public long DroppedRtpPackets => Interlocked.Read(ref droppedRtpPackets);

    /// <summary>Gets the number of SRTCP packets received and authenticated.</summary>
    public long ReceivedRtcpPackets => Interlocked.Read(ref receivedRtcpPackets);

    /// <summary>Gets the number of SRTCP packets that failed authentication or parsing.</summary>
    public long RejectedRtcpPackets => rtcp?.RejectedPackets ?? 0;

    /// <summary>Gets the number of SRTCP reports sent.</summary>
    public long SentRtcpPackets => Interlocked.Read(ref sentRtcpPackets);

    /// <summary>
    /// Gets the peer's latest RTCP reception report about the local stream (its view of loss,
    /// jitter, and the highest sequence received), or null before one arrives.
    /// </summary>
    public RtcpReceptionReportBlock? RemoteReceptionReport => rtcp?.RemoteReport;

    /// <summary>Gets the round-trip time from the peer's latest report about the local stream, or null before one.</summary>
    public TimeSpan? RoundTripTime => rtcp?.RoundTripTime;

    /// <summary>
    /// Starts the receive loop, runs the DTLS-SRTP handshake, and returns the running session, or
    /// null when the handshake or peer verification fails.
    /// </summary>
    public static async ValueTask<WebRtcAudioMediaSession?> StartAsync(
        WebRtcAudioMediaSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Path);
        ArgumentNullException.ThrowIfNull(options.MediaMap);
        ArgumentNullException.ThrowIfNull(options.CodecFactory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InboundFrameCapacity);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RtcpInterval, TimeSpan.Zero);

        var session = new WebRtcAudioMediaSession(options);
        session.receiveLoop = session.ReceiveLoopAsync(session.path, session.receiveStop.Token);
        WebRtcAudioSecurityContext? security;
        try
        {
            security = await WebRtcAudioSecurityContext.CreateAsync(new WebRtcAudioSecurityOptions
            {
                Path = session.dtls,
                SecureHandshake = options.SecureHandshake,
                LocalCertificate = options.LocalCertificate,
                HandshakeOptions = options.HandshakeOptions,
                KeySchedule = options.KeySchedule,
                PacketProtectorFactoryProvider = options.PacketProtectorFactoryProvider,
                PeerIdentityVerifier = options.PeerIdentityVerifier,
                ExpectedPeerIdentity = options.ExpectedPeerIdentity
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (security is null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        session.Activate(security);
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
        dtls.Complete();
        try
        {
            await Task.WhenAll(receiveLoop, sendLoop, rtcpLoop).ConfigureAwait(false);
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
    /// Moves the session to a new ICE path, as after an ICE restart, without a new DTLS
    /// handshake: the DTLS association and SRTP keys carry on (RFC 8445 section 2.4).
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
    public bool UpdateMediaMap(WebRtcAudioMediaMap map)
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

    private void Activate(WebRtcAudioSecurityContext context)
    {
        if (mediaMap.CanSend &&
            TryCreateOutbound(context, out OutboundAudioSink? sink))
        {
            outbound = sink;
            sendLoop = SendLoopAsync(stop.Token);
        }

        uint localSsrc = outbound?.Ssrc ?? options.LocalSsrc ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        rtcp = new WebRtcAudioRtcp(context, localSsrc);
        rtcpLoop = RtcpLoopAsync(rtcp, stop.Token);

        // Holding the media lock while keys appear and early media replays keeps packet order:
        // the receive loop waits here before handling anything newer.
        lock (mediaGate)
        {
            byte[][] replay;
            lock (gate)
            {
                security = context;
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
                    dtls.Deliver(buffer.AsSpan(0, result.BytesWritten));
                    break;
                case DatagramProtocolHint.SrtpOrSrtcp:
                    bool keyed;
                    lock (gate)
                    {
                        keyed = security is not null;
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

        dtls.Complete();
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

        // The RTP header stays in the clear under SRTP; read it before the pump unprotects in place.
        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2, 2));
        uint rtpTimestamp = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4, 4));
        WebRtcAudioInboundStatus status = stream.Pump.ProcessPacket(datagram, length);
        if (status == WebRtcAudioInboundStatus.Success)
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

    private InboundStream? GetInboundStream(uint ssrc, byte payloadType)
    {
        if (inboundStream is { } current && current.Ssrc == ssrc && current.PayloadType == payloadType)
        {
            return current;
        }

        inboundStream?.Dispose();
        inboundStream = null;
        if (security is null ||
            !mediaMap.FormatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding) ||
            !options.CodecFactory.TryCreateDecoder(binding.EncodedFormat, out IAudioDecoder decoder))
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

        var pump = security.CreateInboundAudioPump(ssrc, mediaMap.FormatMap, realtime, inboundSink!);
        inboundStream = new InboundStream(ssrc, payloadType, binding, pump, decoder);
        return inboundStream;
    }

    private bool TryCreateOutbound(WebRtcAudioSecurityContext context, out OutboundAudioSink? sink)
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
        if (!options.CodecFactory.TryCreateEncoder(pcm, binding.EncodedFormat, out IAudioEncoder encoder) ||
            encoder is not IRealtimeAudioEncoder realtime)
        {
            return false;
        }

        uint ssrc = options.LocalSsrc ?? BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(RandomNumberGenerator.GetBytes(2));
        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        WebRtcAudioOutboundPump pump = context.CreateOutboundAudioPump(ssrc, payloadType, map, realtime, queueingSink, sequence, timestamp);
        sink = new OutboundAudioSink(pcm, pump, encoder, payloadType, binding);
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

    private async Task RtcpLoopAsync(WebRtcAudioRtcp reports, CancellationToken cancellationToken)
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

    private static bool TryGetDecodeFormat(WebRtcAudioMediaMap map, out AudioFormat format)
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
        WebRtcAudioInboundPump pump,
        IAudioDecoder decoder) : IDisposable
    {
        public uint Ssrc { get; } = ssrc;

        public byte PayloadType { get; } = payloadType;

        public RtpAudioFormatBinding Binding { get; } = binding;

        public WebRtcAudioInboundPump Pump { get; } = pump;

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
                ObservedAt = DateTimeOffset.UtcNow
            });
        }
    }

    /// <summary>Copies protected packets into pooled slots for the send loop.</summary>
    private sealed class QueueingPacketSink(ChannelWriter<PacketSlot> writer, PacketSlotPool pool) : IWebRtcProtectedPacketSink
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
        public bool TryWriteReport(WebRtcAudioRtcp reports, RtpSenderStatistics? sender, TimeSpan sinceLastSent)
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

    /// <summary>Encodes, packetizes, and protects frames written by the application.</summary>
    private sealed class OutboundAudioSink(
        AudioFormat format,
        WebRtcAudioOutboundPump pump,
        IAudioEncoder encoder,
        byte payloadType,
        RtpAudioFormatBinding binding) : IAudioSink
    {
        private readonly byte[] scratch = new byte[MaxDatagramBytes];
        private readonly object gate = new();
        private long lastSentTimestamp;
        private bool disposed;
        private bool completed;
        private bool sending = true;

        public byte PayloadType { get; } = payloadType;

        public RtpAudioFormatBinding Binding { get; } = binding;

        public uint Ssrc => pump.Ssrc;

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

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public bool TryWrite(in AudioFrame frame)
        {
            lock (gate)
            {
                if (disposed || completed)
                {
                    return false;
                }

                if (!sending)
                {
                    // The renegotiated direction does not send; drop quietly rather than fail the caller.
                    return true;
                }

                var view = new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel);
                if (pump.ProcessFrame(view, scratch) != WebRtcAudioOutboundStatus.Success)
                {
                    return false;
                }

                lastSentTimestamp = Stopwatch.GetTimestamp();
                return true;
            }
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWrite(frame))
            {
                throw new InvalidOperationException("The outbound audio frame could not be encoded and sent; check its format and frame size.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                completed = true;
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            lock (gate)
            {
                disposed = true;
            }

            await encoder.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A DTLS-only view of the path for the handshake provider. Reads come from the session's
    /// receive loop; sends go straight to the path.
    /// </summary>
    private sealed class DtlsView(Func<IDatagramPath> currentPath) : IDatagramPath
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

        // The session owns the real path; the handshake must not dispose it.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
