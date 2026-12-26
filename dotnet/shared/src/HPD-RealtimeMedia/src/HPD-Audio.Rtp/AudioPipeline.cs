#nullable enable

using System.Security.Cryptography;
using System.Threading.Channels;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Media.Rtcp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Rtp;

/// <summary>
/// The audio of one RTP stream: it connects decoded inbound audio and encoded outbound audio to <see cref="IAudioSource"/>
/// and <see cref="IAudioSink"/>, on one <see cref="RtpSender"/> and the <see cref="RtpReceiver"/>s of an
/// <see cref="HPD.Media.RtpTransport.RtpTransport"/>. Everything that belongs to the transport (SRTP, RTCP, SSRCs and
/// sequence numbers, retransmission, latching, the media timeout) is the transport's; the pipeline keeps the audio concerns.
/// </summary>
/// <remarks>
/// <para>
/// Each receiver is read by one loop. Inbound packets the transport authenticated are classified by payload type
/// (<see cref="RtpAudioMediaMap.Classify"/>): audio goes to a decoder chosen by codec (a payload type switch on the same SSRC
/// swaps decoders without restarting the stream; an alias payload type of the same codec changes nothing), RFC 4733 telephone
/// events to an event receiver that reports <see cref="AudioPipelineOptions.TelephoneEventReceived"/>, RFC 3389 comfort noise
/// to a noise generator, and anything else is counted in <see cref="UnknownPayloadPackets"/> and dropped. One remote SSRC is
/// played at a time; a new SSRC restarts the inbound stream. Outbound frames must match <see cref="IAudioSink.PreferredFormat"/>.
/// With a packet time (<see cref="AudioPipelineOptions.SendPacketTime"/>, else the remote <c>a=ptime</c>) frames of any size are
/// regrouped into packets of that duration; without one, each frame must be a size the codec accepts (20 ms is recommended).
/// </para>
/// <para>
/// <see cref="SendDtmfAsync"/> sends DTMF as RFC 4733 telephone events on the audio stream's SSRC and sequence space, or as
/// in-band tones on G.711 and L16 when no telephone-event payload type is negotiated (<see cref="RtpDtmfOptions.Mode"/>).
/// <see cref="AudioPipelineOptions.IdleFill"/> keeps RTP flowing while the application writes nothing.
/// </para>
/// <para>
/// With <see cref="AudioPipelineOptions.JitterBuffer"/>, inbound packets are buffered and played out on a 10 ms media loop; with
/// <see cref="AudioPipelineOptions.Scheduling"/>, outbound frames written ahead of real time are queued and sent one frame duration
/// apart (source scheduling, not network scheduling).
/// </para>
/// <para>
/// The pipeline sets itself as the sender's timeline (<see cref="RtpSender.SetClock"/>) so RTCP sender reports carry the RTP
/// timestamp of the audio schedule, and as its observer (<see cref="RtpSender.SetObserver"/>) so a digit in progress sends its end
/// packets when the transport stops the sender, whichever of the pipeline and the transport hears the renegotiation first. Disposing the pipeline ends it; the sender, the receivers, and the transport belong to
/// whoever made them.
/// </para>
/// <para>
/// Thread safety: every public member may be called from any thread. Inbound media is handled under one lock shared by the
/// receive loops and the playout loop.
/// </para>
/// </remarks>
public sealed partial class AudioPipeline : IAsyncDisposable
{
    private static readonly TimeSpan PlayoutPeriod = TimeSpan.FromMilliseconds(10);

    private readonly AudioPipelineOptions options;
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly CancellationTokenSource stop = new();
    private readonly object mediaGate = new();
    private readonly RtpSender? sender;
    private readonly RtpReceiver[] receivers;
    // The receiving half, made when a map first receives.
    private BoundedAudioFramePipe? inbound;
    private IAudioFrameViewSink? inboundSink;
    private AudioFormat inboundFormat;
    private readonly SemaphoreSlim dtmfSend = new(1, 1);
    private RtpAudioMediaMap mediaMap;
    private Task[] receiveLoops = [];
    private OutboundAudioSink? outbound;
    private long receivedRtpPackets;
    private long droppedRtpPackets;
    private long unknownPayloadPackets;
    private bool disposing;

    private AudioPipeline(AudioPipelineOptions options)
    {
        this.options = options;
        logger = (options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger(AudioPipelineLog.Category);
        time = options.TimeProvider;
        mediaMap = options.MediaMap;
        sender = options.Sender;
        receivers = [.. options.Receivers];
    }

    /// <summary>
    /// Gets decoded audio from the remote peer, or null when no media map has received yet, or the pipeline was given an
    /// <see cref="AudioPipelineOptions.InboundAudioSink"/>. The source is made with the first map that receives, and stays
    /// when a later one stops receiving: nothing arrives until one receives again.
    /// </summary>
    public IAudioSource? InboundAudio => Volatile.Read(ref inbound);

    /// <summary>
    /// Gets the sink for audio to send, or null when no media map has sent yet. It is made with the first map that sends, and
    /// stays when a later one stops sending: what is written meanwhile is dropped. With
    /// <see cref="AudioPipelineOptions.Scheduling"/> it queues frames written ahead of real time,
    /// <see cref="IAudioSink.WriteAsync"/> waits while the queue is full, <see cref="IAudioSink.FlushAsync"/>
    /// waits until the queue is sent, and <see cref="IClearableAudioSink.ClearAsync"/> drops it; without
    /// scheduling nothing is queued.
    /// </summary>
    public IClearableAudioSink? OutboundAudio => Volatile.Read(ref outbound);

    /// <summary>Gets the sender the pipeline sends on, or null for a pipeline that only receives.</summary>
    public RtpSender? Sender => sender;

    /// <summary>Gets the receivers the pipeline reads.</summary>
    public IReadOnlyList<RtpReceiver> Receivers => receivers;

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
    /// Gets the number of RTP packets dropped: failed format checks, unknown payload types, inbound backpressure, packets
    /// the receivers dropped because the pipeline fell behind, and with a jitter buffer duplicates, packets that arrived after
    /// their playout time, and stray packets whose sequence number or timestamp was out of the stream's range and that no later
    /// packet continued (<see cref="RtpJitterBufferStatistics.StrayPackets"/>). Packets the transport refused before they
    /// reached a receiver (failed authentication, an address latching does not take media from) are in
    /// <see cref="RtpTransportStatistics"/>.
    /// </summary>
    public long DroppedRtpPackets
    {
        get
        {
            long dropped = Interlocked.Read(ref droppedRtpPackets);
            foreach (RtpReceiver receiver in receivers)
            {
                dropped += receiver.Statistics.PacketsDropped;
            }

            return dropped;
        }
    }

    /// <summary>
    /// Gets the number of inbound RTP packets the network lost, as the sequence numbers of the remote streams show (RFC 3550
    /// appendix A.3: packets expected less packets received), from the transport's RTCP reception statistics. Zero until a
    /// stream is valid.
    /// </summary>
    public long LostRtpPackets
    {
        get
        {
            long lost = 0;
            foreach (RtpReceiver receiver in receivers)
            {
                lost += receiver.Statistics.PacketsLost;
            }

            return lost;
        }
    }

    /// <summary>
    /// Gets the number of authenticated RTP packets whose payload type the map does not receive (RED, stray video,
    /// an unnegotiated event payload type). They are dropped without restarting the stream.
    /// </summary>
    public long UnknownPayloadPackets => Interlocked.Read(ref unknownPayloadPackets);

    /// <summary>
    /// Gets the jitter buffer's delay and counters, or null when
    /// <see cref="AudioPipelineOptions.JitterBuffer"/> is not set. Counters start afresh when the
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
    /// Gets a value indicating whether <see cref="SendDtmfAsync"/> can send digits now: the pipeline sends, and either a
    /// telephone-event payload type is negotiated or the DTMF mode allows in-band tones and the sending codec is G.711
    /// or L16 (<see cref="RtpDtmfOptions.Mode"/>).
    /// </summary>
    public bool CanSendDtmf => !Volatile.Read(ref disposing) && outbound is { } sink && sink.CanSendDtmf;

    /// <summary>
    /// Gets the packet time outbound audio is regrouped to (<see cref="AudioPipelineOptions.SendPacketTime"/>, else the
    /// remote <c>a=ptime</c>, clamped to the remote <c>a=maxptime</c>, the codec's frame sizes, and the sender's payload
    /// budget), or null when frames go out as written or the pipeline does not send.
    /// </summary>
    public TimeSpan? SendPacketTime => outbound?.PacketTime;

    /// <summary>
    /// Gets the number of outbound frames dropped, without <see cref="AudioPipelineOptions.Scheduling"/>, because a digit
    /// owned their packet-time slots. With scheduling the audio waits instead and nothing is dropped.
    /// </summary>
    public long SuppressedOutboundFrames => outbound?.SuppressedFrames ?? 0;

    /// <summary>
    /// Gets the peer's latest RTCP reception report about the sent stream (its view of loss, jitter, and the highest sequence
    /// received), or null before one arrives.
    /// </summary>
    public RtcpReceptionReportBlock? RemoteReceptionReport => sender?.GetStatistics(0).RemoteReport;

    /// <summary>Gets the round-trip time from the peer's latest report about the sent stream, or null before one.</summary>
    public TimeSpan? RoundTripTime => sender?.GetStatistics(0).RoundTripTime;

    /// <summary>Starts the pipeline: its receive loops, and the outbound audio when the media map sends.</summary>
    /// <param name="options">The options; they are validated up front.</param>
    /// <returns>The running pipeline.</returns>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    /// <exception cref="InvalidOperationException">The media map sends, and the sender has no codec negotiated, or one with another payload type than the one the pipeline sends.</exception>
    public static AudioPipeline Start(AudioPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var pipeline = new AudioPipeline(options);
        pipeline.Activate();
        return pipeline;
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
    /// or a telephone-event clock that differs from the codec's), the digit owns the packet-time slots: with scheduling the
    /// audio queue waits, so nothing is lost and its latency grows by the digit's length; without scheduling frames written
    /// meanwhile are dropped and counted in <see cref="SuppressedOutboundFrames"/>. Otherwise audio and events
    /// interleave. <see cref="IClearableAudioSink.ClearAsync"/> does not cancel digits.
    /// </para>
    /// <para>
    /// Calls run one at a time, in the order they were made. Cancellation lets the digit in progress finish and drops
    /// the rest. Disposing the pipeline or a renegotiation that stops sending ends the digit in progress at once: its
    /// end packets go out back to back.
    /// </para>
    /// </remarks>
    /// <param name="digits">The digits, in order; at least one.</param>
    /// <param name="tone">How long each tone lasts, from 10 ms to 60 s.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    /// <exception cref="ArgumentException"><paramref name="digits"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A digit is not a <see cref="DtmfDigit"/> value, or <paramref name="tone"/> is out of range.</exception>
    /// <exception cref="NotSupportedException">The pipeline cannot send DTMF (<see cref="CanSendDtmf"/> is false).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; digits not started were dropped.</exception>
    /// <exception cref="ObjectDisposedException">The pipeline was disposed.</exception>
    /// <exception cref="InvalidOperationException">The pipeline stopped sending while digits were left.</exception>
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
            throw new NotSupportedException("This pipeline cannot send DTMF: it does not send, or neither telephone events nor an in-band capable codec are negotiated for the DTMF mode.");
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
    /// Ends a digit in progress (its end packets go to the sender at once), stops the loops, and completes
    /// <see cref="InboundAudio"/>. The sender, the receivers, and the transport are not disposed.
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
            sending.EndDtmfNow(new ObjectDisposedException(nameof(AudioPipeline)));
        }

        sender?.SetClock(null);
        sender?.SetObserver(null);
        await stop.CancelAsync().ConfigureAwait(false);

        // Disposing the timer ends the playout loop's wait; the loop takes no token so that its wait stays allocation-free.
        playoutTimer?.Dispose();
        try
        {
            await Task.WhenAll([.. receiveLoops, playoutLoop]).ConfigureAwait(false);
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

        lock (mediaGate)
        {
            DisposeSourcesLocked();
        }

        if (outbound is not null)
        {
            await outbound.DisposeAsync().ConfigureAwait(false);
        }

        stop.Dispose();
        AudioPipelineLog.Stopped(logger, ReceivedRtpPackets, DroppedRtpPackets);
    }

    /// <summary>
    /// Applies the media map of a renegotiated media generation. A map that receives or sends for the first time makes that
    /// half of the pipeline (<see cref="InboundAudio"/>, <see cref="OutboundAudio"/>, the playout loop, the playback tracker);
    /// a half whose direction ends stays idle and comes back with it. The first map that sends needs the pipeline to have a
    /// <see cref="AudioPipelineOptions.Sender"/> with its codec negotiated, and the first that receives a receiver. Payload maps are swapped in place,
    /// so the sender's SSRC and sequence numbers and the timestamps carry on; packets of
    /// payload types the new map keeps are accepted throughout, and decoders of codecs it keeps carry on.
    /// A new direction takes effect at once. The transport's own state (<see cref="RtpTransport.Apply"/>) is the caller's to update:
    /// before this call when the map begins to send, and after it when the map stops sending, so that a digit in progress ends
    /// through a sender that still sends.
    /// </summary>
    /// <returns>
    /// False, leaving the pipeline unchanged, when the new map sends and no longer sends the sending payload type with the same
    /// codec, or the sender's negotiated codec is not on that payload type, or the pipeline has no sender or receiver for a
    /// direction the map opens; that needs a new pipeline.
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

            if (disposing)
            {
                return true;
            }

            if ((map.CanSend && !CanSendWith(map)) || (map.CanReceive && receivers.Length == 0))
            {
                AudioPipelineLog.MediaMapRejected(logger);
                return false;
            }

            mediaMap = map;
            if (outbound is { } sink)
            {
                sink.UpdateFormatMap(map);
            }
            else if (map.CanSend)
            {
                StartSendingLocked();
            }

            ApplyReceiveMapLocked(map);
            AudioPipelineLog.MediaMapUpdated(logger, map.CanReceive, map.CanSend);
            return true;
        }
    }

    /// <summary>
    /// Forgets every remote source and restarts the jitter buffer, as for a new remote: the next packet starts a new inbound stream,
    /// and its first frame is a discontinuity. Call it after <see cref="RtpTransport.UpdateRemote"/>, which restarts the transport's
    /// own reception statistics and media timeout.
    /// </summary>
    public void ResetInbound()
    {
        lock (mediaGate)
        {
            if (!disposing)
            {
                ResetInboundLocked();
                options.CaptureTimeline?.ResetRemote();
            }
        }
    }

    private bool CanSendWith(RtpAudioMediaMap map)
    {
        if (sender?.NegotiatedCodec is not { } negotiated)
        {
            return false;
        }

        if (outbound is not { } sink)
        {
            return negotiated.PayloadType == (options.SendPayloadType ?? map.PrimarySendPayloadType);
        }

        return map.SendFormats.TryGetFormat(sink.PayloadType, out RtpAudioFormatBinding sending) &&
            RtpAudioMediaMap.SameCodec(sending.EncodedFormat, sink.Binding.EncodedFormat) &&
            negotiated.PayloadType == sink.PayloadType;
    }

    private void StartSendingLocked()
    {
        if (TryCreateOutbound(out OutboundAudioSink? sink))
        {
            Volatile.Write(ref outbound, sink);
            sender!.SetClock(sink);
            sender.SetObserver(sink);
        }
    }

    private void StartReceivingLocked()
    {
        if (inboundSink is not null)
        {
            return;
        }

        RtpAudioFormatBinding primary = mediaMap.PrimaryFormat;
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
            var pipe = new BoundedAudioFramePipe(inboundFormat, options.InboundFrameCapacity);
            inboundSink = new CopyingFrameSink(pipe);
            Volatile.Write(ref inbound, pipe);
        }

        if (options.JitterBuffer is not null)
        {
            playoutTimer = new PeriodicTimer(PlayoutPeriod);
            playoutLoop = PlayoutLoopAsync(playoutTimer);
        }
    }

    private void Activate()
    {
        lock (mediaGate)
        {
            if (mediaMap.CanSend)
            {
                StartSendingLocked();
            }

            if (mediaMap.CanReceive)
            {
                StartReceivingLocked();
            }
        }

        receiveLoops = new Task[receivers.Length];
        for (int i = 0; i < receivers.Length; i++)
        {
            // A retransmission that arrives after the jitter buffer would play it is of no use: stop asking for it (design section 6).
            if (options.JitterBuffer is { } buffering)
            {
                receivers[i].RepairHorizon = buffering.MaxDelay;
            }

            receiveLoops[i] = ReceiveLoopAsync(receivers[i], stop.Token);
        }

        AudioPipelineLog.Started(logger, mediaMap.CanReceive, mediaMap.CanSend, receivers.Length);
    }

    private bool TryCreateOutbound(out OutboundAudioSink? sink)
    {
        sink = null;
        RtpAudioFormatMap map = mediaMap.SendFormats;
        byte payloadType = options.SendPayloadType ?? mediaMap.PrimarySendPayloadType;
        if (!map.TryGetFormat(payloadType, out RtpAudioFormatBinding binding))
        {
            return false;
        }

        RtpSender sending = sender!;
        if (sending.NegotiatedCodec is not { } negotiated || negotiated.PayloadType != payloadType)
        {
            throw new InvalidOperationException(
                $"The sender negotiated {(sending.NegotiatedCodec is { } codec ? "payload type " + codec.PayloadType : "no codec")}; the pipeline sends payload type {payloadType}. Apply the transport's parameters for the media map first.");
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

        // RFC 3550 section 5.1: the initial timestamp is random; the sender chooses the sequence number.
        uint timestamp = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        var pump = new RtpAudioOutboundPump(realtime, map, sending, payloadType, timestamp);
        sink = new OutboundAudioSink(pcm, pump, encoder, payloadType, binding, mediaMap, options, sending.TimeProvider, logger) { RateSender = sending };
        RegisterAllocation(sending, encoder, binding.EncodedFormat, sink.OverheadBitsPerSecond);
        return true;
    }

    /// <summary>
    /// Tells the bitrate allocator what the sender needs (design section 6), in the allocator's units: the payload rate plus the per-packet overhead at
    /// the packet rate. An encoder with rate control asks for its own range and enforced
    /// minimum, and its maximum is the rate it was configured with; a fixed-rate codec asks for exactly its rate. The sender's own maximum is
    /// kept when it is lower.
    /// </summary>
    private void RegisterAllocation(RtpSender sending, IAudioEncoder encoder, in EncodedAudioFormat format, long overhead)
    {
        long minimum;
        long maximum;
        if (encoder is IAudioEncoderRateControl control)
        {
            minimum = control.MinimumBitrate;
            maximum = control.MaximumBitrate;
        }
        else
        {
            minimum = maximum = FixedBitrate(format);
        }

        // The allocator counts RTP header, extensions and SRTP tag as well as payload: the request is the encoder's rate plus what each second of packets adds.
        minimum += overhead;
        maximum += overhead;

        sending.SetAllocationParameters(new RtpAllocationParameters
        {
            MinBitrate = minimum,
            EnforceMinimum = true,
            PriorityBitrate = minimum,
            Elastic = false
        });

        RtpSendParameters parameters = sending.GetParameters();
        if (parameters.Encodings.Count != 1)
        {
            return;
        }

        RtpEncodingParameters encoding = parameters.Encodings[0];
        int ceiling = (int)Math.Min(maximum, int.MaxValue);
        if (encoding.MaxBitrate is { } existing && existing < ceiling)
        {
            return;
        }

        try
        {
            sending.SetParameters(parameters with { Encodings = [encoding with { MaxBitrate = ceiling }] });
        }
        catch (InvalidOperationException)
        {
            // Another caller changed the parameters between the read and the write: the allocator keeps the maximum it has.
        }
    }

    /// <summary>The payload bitrate of a codec that cannot change its rate: G.711 and G.722 are 64 kbit/s, L16 is its sample rate times 16 bits.</summary>
    private static long FixedBitrate(in EncodedAudioFormat format) => format.Encoding switch
    {
        AudioEncoding.Pcmu or AudioEncoding.Pcma or AudioEncoding.G722 => 64_000,
        AudioEncoding.L16 or AudioEncoding.L16LittleEndian => (long)(format.RtpClockRate ?? format.SampleRate) * format.ChannelCount * 16,
        _ => RtpAllocationParameters.DefaultAudioMaxBitrate
    };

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
                CaptureTime = frame.CaptureTime,
                ObservedAt = DateTimeOffset.UtcNow
            });
        }
    }
}
