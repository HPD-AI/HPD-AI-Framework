#nullable enable

using System.Net;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Media.Congestion;
using HPD.Media.Rtp;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Calls.Rtp;

/// <summary>
/// An audio codec an RTP call may negotiate: its SDP description and the factory that runs it. A
/// record, so a ready-made codec can be adjusted with <c>with { ... }</c>.
/// </summary>
public sealed record RtpAudioCodec
{
    /// <summary>Gets the SDP rtpmap, which carries the payload type, encoding, clock rate, and channels.</summary>
    public required SdpRtpMap RtpMap { get; init; }

    /// <summary>Gets the SDP fmtp parameters, or null.</summary>
    public string? FmtpParameters { get; init; }

    /// <summary>Gets the factory that creates the encoder and decoder.</summary>
    public required IAudioCodecFactory Factory { get; init; }

    /// <summary>
    /// Gets whether the codec can run, checked when a call writes its description; a codec that
    /// cannot is left out of the offer or answer. Always true by default. A codec backed by a native
    /// library uses it to load the library on first use rather than when the options are read.
    /// </summary>
    public Func<bool> IsAvailable { get; init; } = static () => true;

    /// <summary>Opus at 48 kHz on payload type 111 with in-band FEC, as browsers offer it.</summary>
    public static RtpAudioCodec Opus(IAudioCodecFactory opus) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
        FmtpParameters = "minptime=10;useinbandfec=1",
        Factory = opus
    };

    /// <summary>G.711 µ-law on its static payload type 0.</summary>
    public static RtpAudioCodec Pcmu() => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
        Factory = new G711CodecFactory()
    };

    /// <summary>G.711 A-law on its static payload type 8.</summary>
    public static RtpAudioCodec Pcma() => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 },
        Factory = new G711CodecFactory()
    };

    /// <summary>
    /// Linear 16-bit PCM (L16, RFC 3551 section 4.5.11). Without <paramref name="payloadType"/>, 44.1 kHz
    /// uses its static payload type (10 for stereo, 11 for mono) and every other rate the dynamic
    /// payload type 96. An answer takes the offer's payload type. Frames larger than 1200 bytes go out
    /// as several packets, so every datagram fits in 1500 bytes.
    /// </summary>
    /// <param name="sampleRate">The sample rate and RTP clock rate, 8000 or more.</param>
    /// <param name="channelCount">The number of channels: 1 or 2.</param>
    /// <param name="payloadType">A dynamic payload type (96-127), or the matching static one.</param>
    public static RtpAudioCodec L16(int sampleRate = 16000, int channelCount = 1, byte? payloadType = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, 2);
        byte? staticPayloadType = sampleRate == 44100 ? (byte)(channelCount == 2 ? 10 : 11) : null;
        byte resolved = payloadType ?? staticPayloadType ?? 96;
        if (resolved is < 96 or > 127 && resolved != staticPayloadType)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadType), payloadType, "The payload type must be dynamic (96-127) or the static L16 payload type for this rate and channel count.");
        }

        return new RtpAudioCodec
        {
            RtpMap = new SdpRtpMap
            {
                PayloadType = resolved,
                EncodingName = "L16",
                ClockRate = sampleRate,
                ChannelCount = channelCount == 2 ? 2 : null
            },
            Factory = new L16CodecFactory()
        };
    }

    /// <summary>Combines codecs into one factory: the first available codec that can make a format wins.</summary>
    public static IAudioCodecFactory Combine(IReadOnlyList<RtpAudioCodec> codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return new CodecSet(codecs);
    }

    private sealed class CodecSet(IReadOnlyList<RtpAudioCodec> codecs) : IAudioCodecFactory
    {
        public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder)
        {
            foreach (RtpAudioCodec codec in codecs)
            {
                if (codec.IsAvailable() && codec.Factory.TryCreateDecoder(format, out decoder))
                {
                    return true;
                }
            }

            decoder = null!;
            return false;
        }

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, AudioEncodingOptions encoding, out IAudioEncoder encoder)
        {
            foreach (RtpAudioCodec codec in codecs)
            {
                if (codec.IsAvailable() && codec.Factory.TryCreateEncoder(inputFormat, outputFormat, encoding, out encoder))
                {
                    return true;
                }
            }

            encoder = null!;
            return false;
        }
    }
}

/// <summary>Options every call kind that carries media over RTP shares.</summary>
public abstract record RtpCallOptions : CallOptions
{
    /// <summary>Gets the codecs to offer or accept, in preference order. PCMU by default.</summary>
    public IReadOnlyList<RtpAudioCodec> Codecs { get; init; } = [RtpAudioCodec.Pcmu()];

    /// <summary>Gets the local address to bind; any by default.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>
    /// Gets the UDP ports the call's media socket may use, such as the range a firewall opens, or
    /// null for a port the operating system picks. The call binds the first free port in the range;
    /// when every port is in use, creating the call fails with <see cref="CallFailure.IceFailed"/>
    /// and a message that names the range.
    /// </summary>
    public UdpPortRange? Ports { get; init; }

    /// <summary>Gets the address to advertise when the bind address is a wildcard.</summary>
    public IPAddress? AdvertisedAddress { get; init; }

    /// <summary>Gets the mean RTCP report interval.</summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the jitter buffer for inbound audio, or null to decode each packet as it arrives. Off by
    /// default. Turn it on when the call plays received audio out in real time, such as a bridge to
    /// another call; a consumer such as speech recognition gets the lowest latency without it.
    /// </summary>
    public RtpJitterBufferOptions? JitterBuffer { get; init; }

    /// <summary>
    /// Gets how outbound audio is paced, or null to send each frame as it is written. On by default:
    /// audio written faster than real time, such as synthesized speech, goes out one frame duration
    /// apart, and <see cref="CallAudio.ClearAsync"/> drops what is still queued.
    /// </summary>
    public AudioSendScheduling? Scheduling { get; init; } = new();

    /// <summary>
    /// Gets a value indicating whether the call offers and accepts RFC 4733 telephone events (DTMF), so digits
    /// travel as events beside the audio. On by default.
    /// </summary>
    public bool TelephoneEvents { get; init; } = true;

    /// <summary>Gets how the call sends and receives DTMF: RFC 4733 events, in-band tones, volume, gaps, and suppression.</summary>
    public RtpDtmfOptions Dtmf { get; init; } = new();

    /// <summary>
    /// Gets the resampler quality used when a media pipeline decodes or encodes at another rate than the call's audio
    /// endpoints, such as a codec switch from 16 kHz to 8 kHz after a renegotiation.
    /// </summary>
    public AudioResamplerQuality ResamplerQuality { get; init; } = AudioResamplerQuality.Standard;
}

/// <summary>A call whose media runs over RTP: each audio on an <see cref="RtpAudioChannel"/>, and video, when the call kind carries it, on <see cref="RtpVideoChannel"/>s.</summary>
/// <remarks>
/// <para>
/// A call kind passes <see cref="TelephoneEventHandler"/>, <see cref="RtpAudioChannel.InboundSink"/> of <see cref="Voice"/>,
/// and <see cref="RtpCallOptions.Dtmf"/> to the voice's pipeline, and <see cref="TransportAlertHandler"/> to the transport it
/// runs on: received RFC 4733 digits are then published to <see cref="CallDtmf.ReadAsync"/> once each, at the end of the
/// key press with its duration, and a media timeout fails the call with <see cref="CallFailure.MediaTimeout"/>
/// (<see cref="OnTransportAlert"/>, which a call kind that owns signaling overrides to answer a key expiry).
/// </para>
/// <para>
/// Each audio's endpoints outlive the pipelines beneath them, and each is converted to and from its pipelines at its own
/// edge (<see cref="RtpAudioChannel"/>).
/// </para>
/// <para>
/// <see cref="CallDtmf.SendAsync"/> goes to the voice's <see cref="AudioPipeline.SendDtmfAsync"/>: RFC 4733 events when
/// telephone-event is negotiated, else in-band tones on G.711 or L16 (<see cref="RtpDtmfOptions.Mode"/>).
/// </para>
/// <para>
/// With <see cref="CallAudioOptions.DetectInBandDtmf"/>, a <see cref="DtmfToneDetector"/> runs on the decoded inbound
/// voice and its digits are published with <see cref="DtmfSource.InBand"/>; a digit that also arrives as an RFC 4733
/// event within 200 ms is delivered once (<see cref="DtmfDeduplicator"/>), so an in-band digit is delivered 200 ms
/// after its tone ends.
/// </para>
/// </remarks>
public abstract class RtpCall : Call
{
    private readonly DtmfDeduplicator? deduplicator;
    private readonly Action<DtmfEvent>? deliver;
    private readonly ITimer? releaseTimer;
    private readonly AudioResamplerQuality resamplerQuality;
    private RtpAudioChannel[] channels = [];
    private RtpTransport? transport;
    private RtpCaptureTimeline? captureTimeline;

    // The transport whose refusals the statistics read, kept after it is taken away, and the sum of those replaced:
    // counters never go back during a call.
    private readonly Lock counters = new();
    private RtpTransport? countedTransport;
    private long retiredRefused;

    /// <summary>Initializes the call.</summary>
    /// <param name="id">The call id.</param>
    /// <param name="direction">Which side placed the call.</param>
    /// <param name="identity">Who the call is between and the route that carries it.</param>
    /// <param name="options">The call options.</param>
    protected RtpCall(string id, CallDirection direction, CallIdentity identity, RtpCallOptions options)
        : base(id, direction, identity, options)
    {
        resamplerQuality = options.ResamplerQuality;
        TelephoneEventHandler = OnTelephoneEvent;
        TransportAlertHandler = OnTransportAlert;
        if (options.Audio.DetectInBandDtmf)
        {
            deduplicator = new DtmfDeduplicator();
            deliver = dtmf => PublishDtmf(dtmf);
            releaseTimer = TimeProvider.System.CreateTimer(static state => ((RtpCall)state!).ReleaseHeldDigits(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        // Phone keys are the voice's: only its frames pass the detector.
        Voice = CreateAudioChannel(Audio, deduplicator is null ? null : inner => new InBandDtmfSink(this, inner));
    }

    /// <summary>
    /// Gets the channel of <see cref="Call.Audio"/>, the caller's voice. Its pipeline is the one that sends and receives
    /// <see cref="CallDtmf"/> digits, and its round trip is <see cref="Call.Statistics"/>'.
    /// </summary>
    protected RtpAudioChannel Voice { get; }

    /// <summary>
    /// Makes the channel that runs one audio of the call, once per audio (<see cref="Call.SupportAudio"/>).
    /// </summary>
    /// <param name="audio">An audio of this call.</param>
    /// <param name="inboundTap">What stands before the audio's sink for decoded frames, or null.</param>
    /// <returns>The channel.</returns>
    protected RtpAudioChannel CreateAudioChannel(CallAudio audio, Func<IAudioFrameViewSink, IAudioFrameViewSink>? inboundTap = null)
    {
        var channel = new RtpAudioChannel(SupportAudio(audio), resamplerQuality, inboundTap);
        lock (counters)
        {
            channels = [.. channels, channel];
        }

        return channel;
    }

    /// <summary>Gets the channel of every audio of the call, <see cref="Voice"/> first.</summary>
    protected IReadOnlyList<RtpAudioChannel> AudioChannels => Volatile.Read(ref channels);

    /// <summary>
    /// Gets the running pipeline that sends one audio of the call, or null when it has none, for anything the call does not
    /// expose.
    /// </summary>
    /// <param name="audio">An audio of this call.</param>
    public AudioPipeline? GetPipeline(CallAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        foreach (RtpAudioChannel channel in Volatile.Read(ref channels))
        {
            if (ReferenceEquals(channel.Route.Audio, audio))
            {
                return channel.Pipeline;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the handler for <see cref="AudioPipelineOptions.TelephoneEventReceived"/>: it publishes each completed
    /// event as a <see cref="DtmfEvent"/> from <see cref="DtmfSource.Rfc4733"/> with its start time and duration.
    /// </summary>
    protected Action<RtpTelephoneEventObservation> TelephoneEventHandler { get; }

    /// <summary>Gets the handler for <see cref="RtpTransportOptions.Alert"/>; it calls <see cref="OnTransportAlert"/>.</summary>
    protected Action<RtpTransportAlert> TransportAlertHandler { get; }

    /// <summary>
    /// Gets the one timeline of what the call receives (<see cref="AudioPipelineOptions.CaptureTimeline"/>): every audio and
    /// video pipeline of the call has it, so that the capture times of what they deliver are on one clock. A timeline takes
    /// the sources of one canonical name, so a call kind that receives a stream under another (a LiveKit screen and its
    /// sound) gives that stream its own. The call kind calls
    /// <see cref="RtpCaptureTimeline.Connected"/> when the call connects.
    /// </summary>
    protected RtpCaptureTimeline CaptureTimeline =>
        LazyInitializer.EnsureInitialized(ref captureTimeline, () => new RtpCaptureTimeline(TimeProvider));

    /// <summary>
    /// Gets the RTP transport the call's media runs on (<see cref="SetTransport"/>), or null before it has one, and when its
    /// senders and receivers belong to a transport the call does not own (a LiveKit room's).
    /// </summary>
    public RtpTransport? Transport => Volatile.Read(ref transport);

    /// <inheritdoc />
    public override CallStatistics Statistics
    {
        get
        {
            // The estimate is a measurement only once congestion feedback has arrived; the target before is the start rate.
            RtpBandwidthEstimate? estimate = Transport?.Bandwidth;
            long refused;
            lock (counters)
            {
                refused = retiredRefused + Refused(countedTransport);
            }

            return new CallStatistics
            {
                RoundTripTime = Voice.Pipeline?.RoundTripTime ?? MeasuredRoundTrip(Transport),
                TargetBitrate = estimate?.TargetBitrate,
                AvailableBitrate = estimate is { State: not BandwidthState.NoFeedback } measured ? measured.TargetBitrate : null,
                RefusedPackets = refused
            };
        }
    }

    // The round trip is the transport's, measured by whatever it sends: a call without audio has no audio pipeline to ask.
    private static TimeSpan? MeasuredRoundTrip(RtpTransport? carrying)
    {
        if (carrying is not null)
        {
            foreach (RtpSender sender in carrying.Senders)
            {
                if (sender.GetStatistics(0).RoundTripTime is { } measured)
                {
                    return measured;
                }
            }
        }

        return null;
    }

    // Packets the transport refused before a receiver got them: failed authentication, an address latching does not take
    // media from, no section for the payload type or SSRC.
    private static long Refused(RtpTransport? carrying)
    {
        if (carrying is null)
        {
            return 0;
        }

        RtpTransportStatistics statistics = carrying.Statistics;
        return statistics.DroppedRtpPackets + statistics.RejectedSrtpPackets + statistics.DroppedUnknownSsrcPackets;
    }

    /// <summary>Gets a value indicating whether the voice's running pipeline can send DTMF (<see cref="AudioPipeline.CanSendDtmf"/>).</summary>
    protected override bool CanSendDtmfCore => Voice.Pipeline?.CanSendDtmf ?? false;

    /// <summary>
    /// Checks the media options up front, where a bad value is the caller's mistake rather than a failed connection
    /// later: jitter buffer, scheduling, and DTMF.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    protected static void ValidateMediaOptions(RtpCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.JitterBuffer?.Validate();
        if (options.Scheduling is { } scheduling)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(scheduling.MaxQueuedDuration, TimeSpan.Zero, "options.Scheduling.MaxQueuedDuration");
        }

        ArgumentNullException.ThrowIfNull(options.Audio, "options.Audio");
        ArgumentNullException.ThrowIfNull(options.Audio.Encoding, "options.Audio.Encoding");
        options.Audio.Encoding.Validate();
        ArgumentNullException.ThrowIfNull(options.Dtmf, "options.Dtmf");
        options.Dtmf.Validate();
    }

    /// <inheritdoc />
    protected override ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        Voice.Pipeline is { } running
            ? running.SendDtmfAsync(digits, toneDuration, cancellationToken)
            : throw new CallException(CallFailure.InvalidState, "DTMF can be sent only while the call's media runs.");

    private void OnTelephoneEvent(RtpTelephoneEventObservation observation)
    {
        if (observation.Code > (byte)DtmfDigit.D)
        {
            return;
        }

        PublishOutOfBandDtmf(new DtmfEvent((DtmfDigit)observation.Code, DtmfSource.Rfc4733, observation.StartedAt, observation.Duration));
    }

    /// <summary>
    /// Publishes a digit that arrived out of band (any source but <see cref="DtmfSource.InBand"/>, such as a data channel
    /// message) to <see cref="CallDtmf.ReadAsync"/>: at once, and, with <see cref="CallAudioOptions.DetectInBandDtmf"/>,
    /// through the call's <see cref="DtmfDeduplicator"/>, so the same key found in the audio is delivered once.
    /// <see cref="DtmfEvent.StartedAt"/> must come from the system clock, as the in-band detector's does.
    /// </summary>
    /// <param name="dtmf">The digit.</param>
    protected void PublishOutOfBandDtmf(in DtmfEvent dtmf)
    {
        if (deduplicator is null)
        {
            PublishDtmf(dtmf);
            return;
        }

        deduplicator.Add(dtmf, DateTimeOffset.UtcNow, deliver!);
        ScheduleRelease();
    }

    private void OnInBandDigit(DtmfEvent dtmf)
    {
        deduplicator!.Add(dtmf, DateTimeOffset.UtcNow, deliver!);
        ScheduleRelease();
    }

    private void ReleaseHeldDigits()
    {
        deduplicator!.Release(DateTimeOffset.UtcNow, deliver!);
        ScheduleRelease();
    }

    /// <summary>Arms the release timer for the oldest held in-band digit, so it is delivered even when audio stops.</summary>
    private void ScheduleRelease()
    {
        if (deduplicator!.TryGetNextRelease(out DateTimeOffset at))
        {
            TimeSpan due = at - DateTimeOffset.UtcNow;
            releaseTimer!.Change(due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Handles an alert of the call's transport. A <see cref="RtpTransportAlert.MediaTimeout"/> fails the call with
    /// <see cref="CallFailure.MediaTimeout"/>; a <see cref="RtpTransportAlert.CircuitBreaker"/> (the RFC 8083 breaker stopped the transport's RTP, which is
    /// final) fails it with <see cref="CallFailure.MediaCongested"/>; a <see cref="RtpTransportAlert.KeyExpired"/> is left to the call kind
    /// that negotiates keys, which overrides this to renew them. It runs on a transport thread and must not block.
    /// </summary>
    /// <param name="alert">The condition.</param>
    protected virtual void OnTransportAlert(RtpTransportAlert alert)
    {
        if (IsClosing)
        {
            return;
        }

        switch (alert)
        {
            case RtpTransportAlert.MediaTimeout:
                Fail(CallFailure.MediaTimeout, "No media arrived from the peer within the media timeout.");
                break;
            case RtpTransportAlert.CircuitBreaker:
                // Stopping is final for the transport (design section 4.5): the media is gone, so the call is.
                Fail(CallFailure.MediaCongested, "The circuit breaker stopped the media: the path could not carry what was sent (RFC 8083).");
                break;
        }
    }

    /// <summary>
    /// Sets the RTP transport the call's media runs on, which <see cref="Transport"/> returns and whose statistics are the
    /// call's (<see cref="Call.Statistics"/>), or null once the call has none. What was counted on a transport it replaces stays.
    /// </summary>
    /// <param name="carrying">The transport, or null. A transport the call does not own is not given.</param>
    protected void SetTransport(RtpTransport? carrying)
    {
        lock (counters)
        {
            if (carrying is not null && !ReferenceEquals(countedTransport, carrying))
            {
                retiredRefused += Refused(countedTransport);
                countedTransport = carrying;
            }
        }

        Volatile.Write(ref transport, carrying);
    }

    /// <summary>
    /// Passes decoded inbound frames on to the call's sink and through a <see cref="DtmfToneDetector"/> (first channel).
    /// It runs on the pipeline's media loop; after the first frame it allocates nothing.
    /// </summary>
    private sealed class InBandDtmfSink(RtpCall call, IAudioFrameViewSink inner) : IAudioFrameViewSink
    {
        private readonly Action<DtmfEvent> detected = call.OnInBandDigit;
        private DtmfToneDetector? detector;
        private short[] mono = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            bool accepted = inner.TryWrite(frame);
            int rate = frame.Format.SampleRate;
            int samples = frame.SamplesPerChannel;
            if (rate < 8000 || rate % 100 != 0 || samples <= 0)
            {
                // The detector works on whole 10 ms blocks.
                return accepted;
            }

            if (detector is null || detector.SampleRate != rate)
            {
                detector = new DtmfToneDetector(rate);
            }
            else if ((frame.Flags & AudioFrameFlags.Discontinuity) != 0)
            {
                detector.Reset();
            }

            if (mono.Length < samples)
            {
                mono = new short[samples];
            }

            int stride = frame.Format.ChannelCount * 2;
            ReadOnlySpan<byte> data = frame.Data;
            for (int i = 0; i < samples; i++)
            {
                mono[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data[(i * stride)..]);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            detector.Process(mono.AsSpan(0, samples), now - TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / rate), detected);
            call.deduplicator!.Release(now, call.deliver!);
            return accepted;
        }
    }
}
