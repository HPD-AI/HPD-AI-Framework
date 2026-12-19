#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtcp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Rtp;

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
/// Inbound packets are unprotected once per remote SSRC, with one SRTP context per SSRC, and then
/// classified by payload type (<see cref="RtpAudioMediaMap.Classify"/>): audio goes to a decoder chosen
/// by codec (a payload type switch on the same SSRC swaps decoders without restarting the stream; an
/// alias payload type of the same codec changes nothing), RFC 4733 telephone events to an event
/// receiver that reports <see cref="RtpAudioSessionOptions.TelephoneEventReceived"/>, RFC 3389 comfort
/// noise to a noise generator, and anything else is counted in <see cref="UnknownPayloadPackets"/> and
/// dropped. One remote SSRC is played at a time; a new SSRC restarts the inbound stream. Outbound
/// frames must match <see cref="IAudioSink.PreferredFormat"/>. With a packet time
/// (<see cref="RtpAudioSessionOptions.SendPacketTime"/>, else the remote <c>a=ptime</c>) frames of any size are
/// regrouped into packets of that duration; without one, each frame must be a size the codec accepts (20 ms is
/// recommended).
/// </para>
/// <para>
/// <see cref="SendDtmfAsync"/> sends DTMF as RFC 4733 telephone events on the audio stream's SSRC and sequence
/// space, or as in-band tones on G.711 and L16 when no telephone-event payload type is negotiated
/// (<see cref="RtpDtmfOptions.Mode"/>). <see cref="RtpAudioSessionOptions.IdleFill"/> keeps RTP flowing while the
/// application writes nothing.
/// </para>
/// <para>
/// With <see cref="RtpAudioSessionOptions.JitterBuffer"/>, inbound packets are buffered and played
/// out on a 10 ms media loop; with <see cref="RtpAudioSessionOptions.Pacing"/>, outbound frames
/// written ahead of real time are queued and sent one frame duration apart.
/// </para>
/// <para>
/// RTCP is multiplexed on the same path (RFC 5761) unless <see cref="RtpAudioSessionOptions.RtcpPath"/>
/// gives it its own. Inbound RTCP passes the keying's protection; Sender Reports feed the reception
/// statistics and report blocks about the local stream give <see cref="RoundTripTime"/>. The session
/// sends a protected SR (or RR before it has sent) with SDES CNAME every
/// <see cref="RtpAudioSessionOptions.RtcpInterval"/>, and a final report with BYE when it is disposed
/// (RFC 3550 section 6.6).
/// </para>
/// <para>
/// With <see cref="RtpAudioSessionOptions.Latching"/>, the session sends to the address the peer's
/// valid media comes from (symmetric RTP) and drops packets of other streams from other addresses;
/// <see cref="UpdateRemote"/> applies a new signaled remote and <see cref="UpdateKeyingAsync"/> new SRTP
/// keys mid-call.
/// </para>
/// <para>
/// Thread safety: every public member may be called from any thread. Inbound media is handled under one
/// lock shared by the receive loops and the playout loop.
/// </para>
/// </remarks>
public sealed partial class RtpAudioSession : IAsyncDisposable
{
    private const int ReceiveBufferBytes = 2048;
    private const int MaxDatagramBytes = 1500;
    private const int SendQueueCapacity = 128;
    private static readonly TimeSpan PlayoutPeriod = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan RekeyGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ByeSendTimeout = TimeSpan.FromMilliseconds(250);

    private readonly RtpAudioSessionOptions options;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly KeyingView keyingView;
    private readonly CancellationTokenSource stop = new();
    private readonly Queue<(byte[] Datagram, IPEndPoint? Source)> earlyMedia = new();
    private readonly object gate = new();
    private readonly object mediaGate = new();
    private readonly IDatagramPath? rtcpPath;
    private readonly RtpLatch latch;
    private readonly bool keyed;

    private readonly BoundedAudioFramePipe? inbound;
    private readonly IAudioFrameViewSink? inboundSink;
    private readonly AudioFormat inboundFormat;
    private readonly PacketSlotPool packetSlots = new(SendQueueCapacity + 8);
    private readonly Channel<PacketSlot> sendQueue;
    private readonly QueueingPacketSink queueingSink;
    private readonly SemaphoreSlim pathChange = new(1, 1);
    private readonly SemaphoreSlim dtmfSend = new(1, 1);
    private IDatagramPath path;
    private RtpAudioMediaMap mediaMap;
    private IRtpKeying keying;
    private CancellationTokenSource receiveStop;
    private Task receiveLoop = Task.CompletedTask;
    private Task rtcpReceiveLoop = Task.CompletedTask;
    private Task sendLoop = Task.CompletedTask;
    private Task rtcpLoop = Task.CompletedTask;
    private RtpAudioRtcp? rtcp;
    private long sentRtcpPackets;
    private IPacketProtectorFactory? protectors;
    private OutboundAudioSink? outbound;
    private long receivedRtpPackets;
    private long droppedRtpPackets;
    private long unknownPayloadPackets;
    private long receivedRtcpPackets;
    private int keyExpiredAlerted;
    private bool disposing;

    private RtpAudioSession(RtpAudioSessionOptions options)
    {
        this.options = options;
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(RtpAudioSessionLog.Category);
        time = options.TimeProvider;
        path = options.Path;
        rtcpPath = options.RtcpPath;
        mediaMap = options.MediaMap;
        keying = options.Keying;
        keyed = !ReferenceEquals(options.Keying, RtpKeying.None);
        receiveStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        keyingView = new KeyingView(() => Volatile.Read(ref path));

        // The signaled remotes; an unspecified one (a 0.0.0.0 hold) suspends sending from the start.
        IPEndPoint? rtpRemote = path is ILatchingDatagramPath latchingPath ? latchingPath.CurrentRemoteEndPoint : path.RemoteEndPoint;
        IPEndPoint? rtcpRemote = rtcpPath is null
            ? null
            : rtcpPath is ILatchingDatagramPath latchingRtcp ? latchingRtcp.CurrentRemoteEndPoint : rtcpPath.RemoteEndPoint;
        latch = new RtpLatch(
            options.Latching,
            keyed,
            separateRtcp: rtcpPath is not null,
            time.TimestampFrequency,
            rtpRemote,
            rtcpRemote);
        if (latch.Enabled)
        {
            ApplyRemote(path, latch.RtpRemote);
            if (rtcpPath is not null)
            {
                ApplyRemote(rtcpPath, latch.RtcpRemote);
            }
        }

        // Packets dropped from a full queue go back to the pool, so the pool never runs dry.
        sendQueue = Channel.CreateBounded<PacketSlot>(
            new BoundedChannelOptions(SendQueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            packetSlots.Return);
        queueingSink = new QueueingPacketSink(sendQueue.Writer, packetSlots);
        if (options.MediaMap.CanReceive)
        {
            RtpAudioFormatBinding primary = options.MediaMap.PrimaryFormat;
            inboundFormat = new AudioFormat
            {
                SampleFormat = AudioSampleFormat.Pcm16,
                SampleRate = primary.EncodedFormat.SampleRate,
                ChannelCount = primary.EncodedFormat.ChannelCount
            };
            if (options.InboundAudioSink is { } direct)
            {
                inboundSink = direct;
            }
            else
            {
                inbound = new BoundedAudioFramePipe(inboundFormat, options.InboundFrameCapacity);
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

    /// <summary>
    /// Gets the keying that protects the session (<see cref="RtpKeying.ProtectedByPath"/> when the media path applies SRTP);
    /// after <see cref="UpdateKeyingAsync"/>, the latest keying.
    /// </summary>
    public IRtpKeying Keying => Volatile.Read(ref keying);

    /// <summary>Gets the path the session currently reads and sends on.</summary>
    public IDatagramPath Path => Volatile.Read(ref path);

    /// <summary>Gets the separate RTCP path, or null when RTCP is multiplexed on <see cref="Path"/>.</summary>
    public IDatagramPath? RtcpPath => rtcpPath;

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

    /// <summary>
    /// Gets the number of inbound RTP packets accepted, counted on arrival: audio the decoder or jitter buffer took,
    /// telephone events, and comfort noise.
    /// </summary>
    public long ReceivedRtpPackets => Interlocked.Read(ref receivedRtpPackets);

    /// <summary>
    /// Gets the number of RTP packets dropped: failed protection or format checks, unknown payload types, packets
    /// of another stream from an address latching does not take media from, inbound backpressure, and with a
    /// jitter buffer duplicates, packets that arrived after their playout time, and stray packets whose sequence
    /// number or timestamp was out of the stream's range and that no later packet continued
    /// (<see cref="RtpJitterBufferStatistics.StrayPackets"/>).
    /// </summary>
    public long DroppedRtpPackets => Interlocked.Read(ref droppedRtpPackets);

    /// <summary>
    /// Gets the number of inbound RTP packets the network lost, as the sequence numbers of the remote stream show
    /// (RFC 3550 appendix A.3: packets expected less packets received). Zero until the stream is valid, and zero on a
    /// session with no RTCP.
    /// </summary>
    public long LostRtpPackets => rtcp?.LostPackets ?? 0;

    /// <summary>
    /// Gets the number of authenticated RTP packets whose payload type the map does not receive (RED, stray video,
    /// an unnegotiated event payload type). They are dropped without restarting the stream.
    /// </summary>
    public long UnknownPayloadPackets => Interlocked.Read(ref unknownPayloadPackets);

    /// <summary>Gets how many times latching changed the RTP or RTCP destination (initial latches and switches).</summary>
    public long RemoteSwitches
    {
        get
        {
            lock (mediaGate)
            {
                return latch.RemoteSwitches;
            }
        }
    }

    /// <summary>Gets how many RTP and RTCP packets arrived from an address other than the current remote (with latching).</summary>
    public long PacketsFromUnexpectedSource
    {
        get
        {
            lock (mediaGate)
            {
                return latch.PacketsFromUnexpectedSource;
            }
        }
    }

    /// <summary>Gets the RTP destination, or null while sending is suspended (a 0.0.0.0 hold).</summary>
    public IPEndPoint? RemoteRtpEndPoint
    {
        get
        {
            lock (mediaGate)
            {
                return latch.RtpRemote;
            }
        }
    }

    /// <summary>Gets the separate RTCP path's destination, or null without one or while sending is suspended.</summary>
    public IPEndPoint? RemoteRtcpEndPoint
    {
        get
        {
            lock (mediaGate)
            {
                return rtcpPath is null ? null : latch.RtcpRemote;
            }
        }
    }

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
                    new RtpJitterBufferStatistics(
                        TargetDelay: jitter.InitialDelay,
                        CurrentDelay: TimeSpan.Zero,
                        BufferedPackets: 0,
                        PlayedPackets: 0,
                        LatePackets: 0,
                        ConcealedFrames: 0,
                        FecRecoveredFrames: 0,
                        SilenceFrames: 0,
                        DiscardedPackets: 0,
                        Underruns: 0,
                        Restarts: 0,
                        Resyncs: 0,
                        StrayPackets: 0);
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="SendDtmfAsync"/> can send digits now: the session sends, and either a
    /// telephone-event payload type is negotiated or the DTMF mode allows in-band tones and the sending codec is G.711
    /// or L16 (<see cref="RtpDtmfOptions.Mode"/>).
    /// </summary>
    public bool CanSendDtmf => !Volatile.Read(ref disposing) && outbound is { } sink && sink.CanSendDtmf;

    /// <summary>
    /// Gets the packet time outbound audio is regrouped to (<see cref="RtpAudioSessionOptions.SendPacketTime"/>, else the
    /// remote <c>a=ptime</c>, clamped to the remote <c>a=maxptime</c>, the codec's frame sizes, and a 1500-byte
    /// datagram), or null when frames go out as written or the session does not send.
    /// </summary>
    public TimeSpan? SendPacketTime => outbound?.PacketTime;

    /// <summary>
    /// Gets the number of outbound frames dropped, without <see cref="RtpAudioSessionOptions.Pacing"/>, because a digit
    /// owned their packet-time slots. With pacing the audio waits instead and nothing is dropped.
    /// </summary>
    public long SuppressedOutboundFrames => outbound?.SuppressedFrames ?? 0;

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

    /// <summary>Starts the receive loops, runs the keying, and returns the running session.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    /// <exception cref="Exception">The keying failed; <see cref="IRtpKeying.EstablishAsync"/> says how.</exception>
    public static async ValueTask<RtpAudioSession> StartAsync(
        RtpAudioSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var session = new RtpAudioSession(options);
        session.receiveLoop = session.ReceiveLoopAsync(session.path, session.receiveStop.Token);
        if (session.rtcpPath is not null)
        {
            session.rtcpReceiveLoop = session.RtcpReceiveLoopAsync(session.rtcpPath, session.stop.Token);
        }

        IPacketProtectorFactory protection;
        try
        {
            protection = await options.Keying.EstablishAsync(session.keyingView, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (session.logger.IsEnabled(LogLevel.Debug))
            {
                RtpAudioSessionLog.KeyingFailed(session.logger, RtpAudioSessionLog.LocalEndPointOf(session.path), exception);
            }

            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        session.Activate(protection);
        if (session.logger.IsEnabled(LogLevel.Debug))
        {
            RtpAudioSessionLog.SessionStarted(session.logger, RtpAudioSessionLog.LocalEndPointOf(session.path), options.MediaMap.CanReceive, options.MediaMap.CanSend);
        }

        return session;
    }

    /// <summary>
    /// Sends DTMF digits, one event or tone per digit, in order, and returns after the last one is out: after its last
    /// RFC 4733 end packet, or when its in-band tone has been sent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a negotiated telephone-event payload type (RFC 4733), each digit is a run of event packets, one per packet
    /// time, on the audio stream's SSRC and sequence space: the first carries the marker and one packet time of
    /// duration, each next one grows by a packet time until the tone duration, then
    /// <see cref="RtpDtmfOptions.EndPacketCount"/> end packets follow one packet time apart; all carry the digit's
    /// start timestamp, and the audio timeline continues after the slots the digit used. A segment longer than 0xFFFF
    /// clock units continues in a new segment (RFC 4733 section 2.5.1.3). <see cref="RtpDtmfOptions.InterDigitGap"/>
    /// separates digits.
    /// </para>
    /// <para>
    /// Without one, in <see cref="RtpDtmfMode.Auto"/> or <see cref="RtpDtmfMode.InBand"/> on G.711 or L16, each digit is
    /// a Q.23 tone pair (<see cref="DtmfToneGenerator"/>) that replaces the audio, followed by the inter-digit gap (at
    /// least 40 ms) as silence.
    /// </para>
    /// <para>
    /// While a digit plays, with <see cref="RtpDtmfOptions.SuppressAudioDuringEvents"/> (and always for in-band tones
    /// or a telephone-event clock that differs from the codec's), the digit owns the packet-time slots: with pacing the
    /// audio queue waits, so nothing is lost and its latency grows by the digit's length; without pacing frames written
    /// meanwhile are dropped and counted in <see cref="SuppressedOutboundFrames"/>. Otherwise audio and events
    /// interleave. <see cref="IClearableAudioSink.ClearAsync"/> does not cancel digits.
    /// </para>
    /// <para>
    /// Calls run one at a time, in the order they were made. Cancellation lets the digit in progress finish and drops
    /// the rest. Disposing the session or a renegotiation that stops sending ends the digit in progress at once: its
    /// end packets go out back to back.
    /// </para>
    /// </remarks>
    /// <param name="digits">The digits, in order; at least one.</param>
    /// <param name="tone">How long each tone lasts, from 10 ms to 60 s.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    /// <exception cref="ArgumentException"><paramref name="digits"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A digit is not a <see cref="DtmfDigit"/> value, or <paramref name="tone"/> is out of range.</exception>
    /// <exception cref="NotSupportedException">The session cannot send DTMF (<see cref="CanSendDtmf"/> is false).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; digits not started were dropped.</exception>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    /// <exception cref="InvalidOperationException">The session stopped sending while digits were left.</exception>
    public async ValueTask SendDtmfAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan tone, CancellationToken cancellationToken = default)
    {
        if (digits.IsEmpty)
        {
            throw new ArgumentException("At least one DTMF digit is required.", nameof(digits));
        }

        foreach (DtmfDigit digit in digits.Span)
        {
            if (digit is < DtmfDigit.Zero or > DtmfDigit.D)
            {
                throw new ArgumentOutOfRangeException(nameof(digits), digit, "The value is not a DTMF digit.");
            }
        }

        if (tone < TimeSpan.FromMilliseconds(10) || tone > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(nameof(tone), tone, "A DTMF tone lasts from 10 ms to 60 s.");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing), this);
        if (outbound is not { } sink || !sink.CanSendDtmf)
        {
            throw new NotSupportedException("This session cannot send DTMF: it does not send, or neither telephone events nor an in-band capable codec are negotiated for the DTMF mode.");
        }

        // SemaphoreSlim releases asynchronous waiters in arrival order, so concurrent calls go out first come, first served.
        await dtmfSend.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < digits.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing), this);

                // A digit still waiting for the inter-digit gap is dropped on cancellation; one that has begun is not
                // cancellable, since a cut-short event or tone would be misread by the peer.
                ValueTask sent = sink.SendDigit(digits.Span[i], tone);
                using (cancellationToken.CanBeCanceled
                    ? cancellationToken.UnsafeRegister(static (state, token) => ((OutboundAudioSink)state!).CancelPendingDigit(token), sink)
                    : default)
                {
                    await sent.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            dtmfSend.Release();
        }
    }

    /// <summary>
    /// Ends a digit in progress (its end packets go out at once), sends a final RTCP report with BYE (best effort),
    /// stops the loops, and completes <see cref="InboundAudio"/>. The paths are not disposed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (mediaGate)
        {
            if (disposing)
            {
                return;
            }

            disposing = true;
        }

        if (outbound is { } sending)
        {
            sending.EndDtmfNow(new ObjectDisposedException(nameof(RtpAudioSession)));
            await DrainSendQueueAsync().ConfigureAwait(false);
        }

        await SendByeAsync().ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        sendQueue.Writer.TryComplete();
        keyingView.Complete();

        // Disposing the timers ends the playout loop's wait; the loop takes no token so that its
        // wait stays allocation-free.
        playoutTimer?.Dispose();
        inactivityTimer?.Dispose();
        try
        {
            await Task.WhenAll(receiveLoop, rtcpReceiveLoop, sendLoop, rtcpLoop, playoutLoop).ConfigureAwait(false);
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
        lock (mediaGate)
        {
            DisposeSourcesLocked();
        }

        if (outbound is not null)
        {
            await outbound.DisposeAsync().ConfigureAwait(false);
        }

        stop.Dispose();
        RtpAudioSessionLog.SessionStopped(logger, ReceivedRtpPackets, DroppedRtpPackets, ReceivedRtcpPackets, SentRtcpPackets);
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
            catch (Exception exception) when (!stop.IsCancellationRequested)
            {
                // Keep using the old path; it is still valid while its ICE consent holds.
                RtpAudioSessionLog.PathReplaceFailed(logger, exception);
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

            if (logger.IsEnabled(LogLevel.Debug))
            {
                RtpAudioSessionLog.PathReplaced(logger, RtpAudioSessionLog.LocalEndPointOf(next), RtpAudioSessionLog.RemoteEndPointOf(next));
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
    /// payload types the new map keeps are accepted throughout, and decoders of codecs it keeps carry on.
    /// A new direction takes effect at once: a session that stops receiving suspends its media timeout.
    /// </summary>
    /// <returns>
    /// False, leaving the session unchanged, when the new map no longer sends the sending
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
                (!map.SendFormats.TryGetFormat(sink.PayloadType, out RtpAudioFormatBinding sending) ||
                 !RtpAudioMediaMap.SameCodec(sending.EncodedFormat, sink.Binding.EncodedFormat)))
            {
                RtpAudioSessionLog.MediaMapRejected(logger);
                return false;
            }

            mediaMap = map;
            outbound?.UpdateFormatMap(map);
            ApplyReceiveMapLocked(map);
            RtpAudioSessionLog.MediaMapUpdated(logger, map.CanReceive, map.CanSend);
            return true;
        }
    }

    /// <summary>
    /// Applies a new signaled remote, as a re-INVITE that changes the connection address or port does, or a hold
    /// with <c>c=0.0.0.0</c>. Latching starts over (a new SSRC is accepted), the inbound stream and jitter buffer
    /// restart, and the media timeout restarts.
    /// </summary>
    /// <param name="rtp">The RTP remote; null, an unspecified address, or port 0 suspends sending.</param>
    /// <param name="rtcp">The separate RTCP path's remote (ignored with rtcp-mux); null, an unspecified address, or port 0 suspends RTCP sending.</param>
    /// <returns>False, changing nothing, when the media path (or the RTCP path) is not an <see cref="ILatchingDatagramPath"/>.</returns>
    public bool UpdateRemote(IPEndPoint? rtp, IPEndPoint? rtcp)
    {
        if (Volatile.Read(ref path) is not ILatchingDatagramPath rtpTarget ||
            (rtcpPath is not null && rtcpPath is not ILatchingDatagramPath))
        {
            return false;
        }

        lock (mediaGate)
        {
            if (disposing)
            {
                return false;
            }

            IPEndPoint? oldRtp = latch.RtpRemote;
            IPEndPoint? oldRtcp = latch.RtcpRemote;
            latch.Reset(rtp, rtcpPath is null ? null : rtcp);
            ApplyRemote(rtpTarget, latch.RtpRemote);
            if (rtcpPath is not null)
            {
                ApplyRemote(rtcpPath, latch.RtcpRemote);
            }

            ResetInboundLocked();
            RestartInactivityLocked();
            if (!SameRemote(oldRtp, latch.RtpRemote))
            {
                ReportRemoteChange(new RtpRemoteChange(oldRtp, latch.RtpRemote, IsRtcp: false, RtpRemoteChangeReason.Signaled));
            }

            if (rtcpPath is not null && !SameRemote(oldRtcp, latch.RtcpRemote))
            {
                ReportRemoteChange(new RtpRemoteChange(oldRtcp, latch.RtcpRemote, IsRtcp: true, RtpRemoteChangeReason.Signaled));
            }
        }

        return true;
    }

    /// <summary>
    /// Switches to new SRTP keys mid-call, as an SDES re-offer with a new key does (RFC 4568 section 7.1.4). Outbound
    /// packets use the new keys from the next one. Inbound packets try the new keys first and the previous ones for a
    /// 2 s grace period, or until a packet of that SSRC authenticates with the new keys. Each key gets a fresh replay
    /// window and rollover counter; SSRCs, sequence numbers, and timestamps carry on.
    /// </summary>
    /// <param name="keying">The new keying, such as <see cref="RtpKeying.Sdes"/> with the new material.</param>
    /// <param name="cancellationToken">A token that cancels establishing the keys.</param>
    /// <exception cref="ObjectDisposedException">The session is disposed.</exception>
    public async ValueTask UpdateKeyingAsync(IRtpKeying keying, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keying);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposing), this);
        IPacketProtectorFactory next = await keying.EstablishAsync(keyingView, cancellationToken).ConfigureAwait(false);
        lock (mediaGate)
        {
            ObjectDisposedException.ThrowIf(disposing, this);
            IPacketProtectorFactory? previous;
            lock (gate)
            {
                previous = protectors;
                protectors = next;
            }

            RekeyInboundLocked(previous, next);
            Volatile.Write(ref this.keying, keying);
            outbound?.UpdateProtector(next.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, outbound.Ssrc));
            rtcp?.Rekey(next, RekeyGrace);
            Interlocked.Exchange(ref keyExpiredAlerted, 0);
        }

        RtpAudioSessionLog.KeysUpdated(logger);
    }

    private static bool SameRemote(IPEndPoint? left, IPEndPoint? right) =>
        left is null ? right is null : RtpLatch.Same(left, right);

    private static void ApplyRemote(IDatagramPath target, IPEndPoint? remote)
    {
        if (target is ILatchingDatagramPath latching)
        {
            latching.SetRemoteEndPoint(remote);
        }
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
        rtcp = new RtpAudioRtcp(context, localSsrc, options.CanonicalName ?? (options.Path as IRtpStreamPath)?.CanonicalName, time);
        rtcpLoop = RtcpLoopAsync(rtcp, stop.Token);

        // Holding the media lock while keys appear and early media replays keeps packet order:
        // the receive loop waits here before handling anything newer.
        lock (mediaGate)
        {
            (byte[] Datagram, IPEndPoint? Source)[] replay;
            lock (gate)
            {
                protectors = context;
                replay = [.. earlyMedia];
                earlyMedia.Clear();
            }

            StartInactivityLocked();
            foreach ((byte[] datagram, IPEndPoint? source) in replay)
            {
                HandleMediaLocked(datagram, datagram.Length, source);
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
                            earlyMedia.Enqueue((buffer.AsSpan(0, result.BytesWritten).ToArray(), result.RemoteEndPoint));
                        }
                    }

                    if (keyed)
                    {
                        HandleMedia(buffer, result.BytesWritten, result.RemoteEndPoint);
                    }

                    break;
            }
        }

        keyingView.Complete();
    }

    /// <summary>Reads the separate RTCP path: every datagram is SRTCP for the session's RTCP state.</summary>
    private async Task RtcpReceiveLoopAsync(IDatagramPath source, CancellationToken cancellationToken)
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
                return;
            }

            if (!result.HasDatagram)
            {
                return;
            }

            // RTCP before keying completes is dropped: reports are periodic, and the next one follows.
            if (Volatile.Read(ref rtcp) is not { } reports || result.BytesWritten < 8 || (buffer[0] >> 6) != 2)
            {
                continue;
            }

            lock (mediaGate)
            {
                if (disposing)
                {
                    return;
                }

                RtcpReceiveStatus status = reports.HandleSrtcp(buffer, result.BytesWritten);
                if (status == RtcpReceiveStatus.Accepted)
                {
                    Interlocked.Increment(ref receivedRtcpPackets);
                }
                else if (status == RtcpReceiveStatus.KeyExpired)
                {
                    RaiseKeyExpired();
                }

                latch.OnRtcp(result.RemoteEndPoint, status == RtcpReceiveStatus.Accepted, time.GetTimestamp(), out RtpRemoteChange? change);
                if (change is { } moved)
                {
                    ApplyRemote(source, moved.New);
                    ReportRemoteChange(moved);
                }
            }
        }
    }

    private void HandleMedia(byte[] datagram, int length, IPEndPoint? source)
    {
        lock (mediaGate)
        {
            HandleMediaLocked(datagram, length, source);
        }
    }

    private bool TryCreateOutbound(IPacketProtectorFactory context, out OutboundAudioSink? sink)
    {
        sink = null;
        RtpAudioFormatMap map = mediaMap.SendFormats;
        byte payloadType = options.SendPayloadType ?? mediaMap.PrimarySendPayloadType;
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
            timestamp)
        {
            // A stream of a bundled transport writes the level into the ssrc-audio-level extension (RFC 6464).
            MeasuresAudioLevel = Volatile.Read(ref path) is IRtpStreamPath
        };
        sink = new OutboundAudioSink(pcm, pump, encoder, payloadType, binding, mediaMap, options, RaiseKeyExpired);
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
                        // RTCP goes on its own path when the session has one (RFC 3550: RTP port + 1).
                        IDatagramPath target = slot.IsRtcp && rtcpPath is not null ? rtcpPath : Volatile.Read(ref path);
                        if (!slot.IsRtcp && target is IRtpStreamPath stream)
                        {
                            await stream.SendRtpAsync(slot.Buffer.AsMemory(0, slot.Length), slot.AudioLevel, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await target.SendAsync(slot.Buffer.AsMemory(0, slot.Length), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (InvalidOperationException) when (!slot.IsRtcp || rtcpPath is null)
                    {
                        // ICE consent expired; the path refuses to send.
                        return;
                    }
                    catch (Exception ex) when (slot.IsRtcp && rtcpPath is not null && ex is InvalidOperationException or System.Net.Sockets.SocketException)
                    {
                        // A failed RTCP send (an ICMP error from a closed peer port) must not stop the media.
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

                if (queueingSink.TryWriteReport(reports, sender, sinceLastSent, out bool keyExpired))
                {
                    Interlocked.Increment(ref sentRtcpPackets);
                }
                else if (keyExpired)
                {
                    RaiseKeyExpired();
                }

                timer.Period = Randomized(interval);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Gives the send loop a moment to send what is queued, such as a digit's last end packets, before the loops stop.</summary>
    private async Task DrainSendQueueAsync()
    {
        long deadline = Environment.TickCount64 + (long)ByeSendTimeout.TotalMilliseconds;
        while (sendQueue.Reader.Count > 0 && Environment.TickCount64 < deadline && !sendLoop.IsCompleted)
        {
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>Sends the closing compound report with BYE straight to the RTCP destination, best effort (RFC 3550 section 6.6).</summary>
    private async Task SendByeAsync()
    {
        if (Volatile.Read(ref rtcp) is not { } reports)
        {
            return;
        }

        RtpSenderStatistics? sender = null;
        TimeSpan sinceLastSent = TimeSpan.Zero;
        if (outbound is { } sink && sink.TryGetSenderStatistics(out RtpSenderStatistics statistics, out sinceLastSent))
        {
            sender = statistics;
        }

        byte[] buffer = new byte[MaxDatagramBytes];
        if (!reports.TryBuildBye(sender, sinceLastSent, buffer, out int length))
        {
            return;
        }

        IDatagramPath target = rtcpPath ?? Volatile.Read(ref path);
        try
        {
            using var timeout = new CancellationTokenSource(ByeSendTimeout);
            await target.SendAsync(buffer.AsMemory(0, length), timeout.Token).ConfigureAwait(false);
            Interlocked.Increment(ref sentRtcpPackets);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            // Best effort: the peer learns of the end from signaling or its own timeout.
        }
    }

    /// <summary>Reports <see cref="RtpSessionAlert.KeyExpired"/> once until new keys arrive.</summary>
    private void RaiseKeyExpired()
    {
        if (Interlocked.Exchange(ref keyExpiredAlerted, 1) == 0)
        {
            RtpAudioSessionLog.KeyExpired(logger);
            options.Alert?.Invoke(RtpSessionAlert.KeyExpired);
        }
    }

    /// <summary>Logs a change of the remote the session sends to and reports it through <see cref="RtpAudioSessionOptions.RemoteChanged"/>.</summary>
    private void ReportRemoteChange(in RtpRemoteChange change)
    {
        RtpAudioSessionLog.RemoteChanged(logger, change);
        options.RemoteChanged?.Invoke(change);
    }

    private static TimeSpan Randomized(TimeSpan interval) =>
        interval * (0.5 + Random.Shared.NextDouble());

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
        public bool TryWrite(ReadOnlySpan<byte> packet) => TryWrite(packet, RtpAudioLevel.None);

        public bool TryWrite(ReadOnlySpan<byte> packet, RtpAudioLevel audioLevel)
        {
            if (packet.Length > MaxDatagramBytes)
            {
                return false;
            }

            PacketSlot slot = pool.Rent();
            packet.CopyTo(slot.Buffer);
            slot.Length = packet.Length;
            slot.IsRtcp = false;
            slot.AudioLevel = audioLevel;
            if (writer.TryWrite(slot))
            {
                return true;
            }

            pool.Return(slot);
            return false;
        }

        /// <summary>Builds a protected RTCP report straight into a pooled slot and queues it.</summary>
        public bool TryWriteReport(RtpAudioRtcp reports, RtpSenderStatistics? sender, TimeSpan sinceLastSent, out bool keyExpired)
        {
            PacketSlot slot = pool.Rent();
            if (reports.TryBuildReport(sender, sinceLastSent, slot.Buffer, out int length, out keyExpired))
            {
                slot.Length = length;
                slot.IsRtcp = true;
                slot.AudioLevel = RtpAudioLevel.None;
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

        /// <summary>Gets or sets whether the slot holds RTCP, which goes on the RTCP path when there is one.</summary>
        public bool IsRtcp { get; set; }

        /// <summary>Gets or sets the RFC 6464 level of an audio packet, for a path that carries it.</summary>
        public RtpAudioLevel AudioLevel { get; set; }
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
