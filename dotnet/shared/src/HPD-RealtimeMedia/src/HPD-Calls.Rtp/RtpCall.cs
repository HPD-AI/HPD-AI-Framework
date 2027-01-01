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

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, out IAudioEncoder encoder)
        {
            foreach (RtpAudioCodec codec in codecs)
            {
                if (codec.IsAvailable() && codec.Factory.TryCreateEncoder(inputFormat, outputFormat, out encoder))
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

/// <summary>A call whose media runs over RTP: audio on an <see cref="AudioPipeline"/>, and video, when the call kind carries it, on <see cref="RtpVideoChannel"/>s.</summary>
/// <remarks>
/// <para>
/// A call kind passes <see cref="TelephoneEventHandler"/>, <see cref="PipelineInboundAudioSink"/>, and
/// <see cref="RtpCallOptions.Dtmf"/> to the pipeline it starts, and <see cref="TransportAlertHandler"/> to the transport it
/// runs on: received RFC 4733 digits are then published to <see cref="CallDtmf.ReadAsync"/> once each, at the end of the
/// key press with its duration, and a media timeout fails the call with <see cref="CallFailure.MediaTimeout"/>
/// (<see cref="OnTransportAlert"/>, which a call kind that owns signaling overrides to answer a key expiry).
/// </para>
/// <para>
/// The call's audio endpoints (<see cref="CallAudio.Inbound"/>, <see cref="CallAudio.Outbound"/>) outlive the
/// pipelines beneath them: <see cref="SetPipeline"/> may be called again with a replacement pipeline (new keys,
/// a new codec, a new path), and <see cref="DetachPipeline"/> leaves the endpoints with no pipeline. A pipeline that
/// decodes or encodes at another rate or channel count than the endpoints is converted at the call's edge, so the
/// endpoint format never changes during a call: rates are resampled (<see cref="RtpCallOptions.ResamplerQuality"/>),
/// stereo becomes mono by averaging the two channels, and mono becomes stereo by copying the one channel to both. The
/// resampler runs on the side with fewer channels.
/// </para>
/// <para>
/// <see cref="CallDtmf.SendAsync"/> goes to <see cref="AudioPipeline.SendDtmfAsync"/>: RFC 4733 events when
/// telephone-event is negotiated, else in-band tones on G.711 or L16 (<see cref="RtpDtmfOptions.Mode"/>).
/// </para>
/// <para>
/// With <see cref="CallAudioOptions.DetectInBandDtmf"/>, a <see cref="DtmfToneDetector"/> runs on the decoded inbound
/// audio and its digits are published with <see cref="DtmfSource.InBand"/>; a digit that also arrives as an RFC 4733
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
    private IAudioFrameViewSink? pipelineInboundSink;
    private AudioPipeline? pipeline;
    private RtpTransport? transport;
    private RtpCaptureTimeline? captureTimeline;

    // The pipeline and transport whose counters the statistics read, kept after a detach, and the sums of those replaced:
    // counters never go back during a call.
    private readonly Lock counters = new();
    private AudioPipeline? countedPipeline;
    private RtpTransport? countedTransport;
    private long retiredReceived;
    private long retiredDropped;
    private long retiredLost;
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
    /// video pipeline of the call has it, so that the capture times of what they deliver are on one clock. The call kind calls
    /// <see cref="RtpCaptureTimeline.Connected"/> when the call connects.
    /// </summary>
    protected RtpCaptureTimeline CaptureTimeline =>
        LazyInitializer.EnsureInitialized(ref captureTimeline, () => new RtpCaptureTimeline(TimeProvider));

    /// <summary>Gets the running audio pipeline once connected, or null when the call runs none, for anything the call does not expose.</summary>
    public AudioPipeline? Pipeline => Volatile.Read(ref pipeline);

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
                RoundTripTime = Pipeline?.RoundTripTime ?? MeasuredRoundTrip(Transport),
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

    /// <inheritdoc />
    /// <remarks>The counters add up every audio pipeline of the call, including pipelines a renegotiation replaced.</remarks>
    protected override AudioStatistics ReadAudioStatistics()
    {
        lock (counters)
        {
            return new AudioStatistics
            {
                ReceivedPackets = retiredReceived + (countedPipeline?.ReceivedRtpPackets ?? 0),
                DroppedPackets = retiredDropped + (countedPipeline?.DroppedRtpPackets ?? 0),
                LostPackets = retiredLost + (countedPipeline?.LostRtpPackets ?? 0)
            };
        }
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

    /// <summary>Gets a value indicating whether the running pipeline can send DTMF (<see cref="AudioPipeline.CanSendDtmf"/>).</summary>
    protected override bool CanSendDtmfCore => Pipeline?.CanSendDtmf ?? false;

    /// <summary>
    /// Gets the sink to pass as <see cref="AudioPipelineOptions.InboundAudioSink"/>: <see cref="CallAudio.Inbound"/>'s
    /// sink, through the in-band DTMF detector when <see cref="CallAudioOptions.DetectInBandDtmf"/> is on. It takes nothing
    /// while the call does not receive. Null before the audio endpoints exist.
    /// </summary>
    /// <remarks>
    /// The same sink serves every pipeline of the call, one pipeline at a time, including a replacement pipeline that
    /// decodes at another rate or channel count: frames at a rate other than the endpoint's are resampled to it, mono
    /// and stereo frames are converted to the endpoint's channel count, and a change of the incoming format restarts
    /// the resampler. Frames with more than two channels, or at a rate the resampler does not support, are dropped.
    /// </remarks>
    protected IAudioFrameViewSink? PipelineInboundAudioSink
    {
        get
        {
            if (pipelineInboundSink is not null)
            {
                return pipelineInboundSink;
            }

            if (InboundFrameSink is not { } inner || AudioEndpointFormat is not { } format)
            {
                return null;
            }

            IAudioFrameViewSink endpoint = deduplicator is null ? inner : new InBandDtmfSink(this, inner);
            return pipelineInboundSink = new EndpointFormatSink(endpoint, format, resamplerQuality);
        }
    }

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

        ArgumentNullException.ThrowIfNull(options.Dtmf, "options.Dtmf");
        options.Dtmf.Validate();
    }

    /// <inheritdoc />
    protected override ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        Pipeline is { } running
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
    /// Sets the running pipeline and sends <see cref="CallAudio.Outbound"/> to it once the outbound path is open
    /// (<see cref="Call.OpenOutbound"/>). Call it again with a replacement pipeline to re-attach the same audio
    /// endpoints to it; they are never recreated. When the pipeline encodes at another rate or channel count than the
    /// endpoints, the outbound audio is converted to it. <see cref="CallAudio.Playback"/> follows the pipeline's sent position
    /// (<see cref="AudioPlaybackAccuracy.Sent"/>); a replacement pipeline continues the timeline from what had been sent.
    /// </summary>
    /// <param name="running">The pipeline; it sends mono or stereo at a rate the resampler supports.</param>
    /// <exception cref="ArgumentException">The pipeline sends a channel count or a rate the call's endpoints cannot be converted to.</exception>
    protected void SetPipeline(AudioPipeline running)
    {
        ArgumentNullException.ThrowIfNull(running);
        IAudioSink? target = AdaptOutbound(running.OutboundAudio);
        lock (counters)
        {
            if (countedPipeline is { } previous && !ReferenceEquals(previous, running))
            {
                retiredReceived += previous.ReceivedRtpPackets;
                retiredDropped += previous.DroppedRtpPackets;
                retiredLost += previous.LostRtpPackets;
            }

            countedPipeline = running;
        }

        Volatile.Write(ref pipeline, running);

        // The pipeline's sink tracks playback even when a conversion wraps it.
        AttachOutbound(target, running.OutboundAudio as IAudioPlaybackTracker);
    }

    /// <summary>
    /// Leaves the audio endpoints with no pipeline, such as when the media is released before a replacement exists:
    /// outbound frames are dropped and <see cref="Pipeline"/> is null until the next <see cref="SetPipeline"/>. The
    /// pipeline is not disposed; its owner disposes it.
    /// </summary>
    /// <returns>The pipeline that was attached, or null.</returns>
    protected AudioPipeline? DetachPipeline()
    {
        AttachOutbound(null);
        return Interlocked.Exchange(ref pipeline, null);
    }

    /// <summary>
    /// Puts the conversions between the outbound endpoint and a pipeline sink in another format: channel mixing on the
    /// side with fewer channels, so the resampler runs on the smaller channel count (stereo is mixed to mono before
    /// resampling; mono is resampled before it is copied to stereo).
    /// </summary>
    private IAudioSink? AdaptOutbound(IClearableAudioSink? sink)
    {
        if (sink is null || AudioEndpointFormat is not { } endpoint || sink.PreferredFormat is not { } wanted ||
            (wanted.SampleRate == endpoint.SampleRate && wanted.ChannelCount == endpoint.ChannelCount))
        {
            return sink;
        }

        if (!AudioChannelMixer.IsSupported(endpoint.ChannelCount, wanted.ChannelCount))
        {
            throw new ArgumentException($"The pipeline sends {wanted.ChannelCount} channel(s) but the call's audio has {endpoint.ChannelCount}; only mono and stereo convert.", nameof(sink));
        }

        int channels = Math.Min(endpoint.ChannelCount, wanted.ChannelCount);
        if (wanted.SampleRate != endpoint.SampleRate && !AudioResampler.IsSupported(endpoint.SampleRate, wanted.SampleRate, channels))
        {
            throw new ArgumentException($"The call's audio at {endpoint.SampleRate} Hz cannot be resampled to the pipeline's {wanted.SampleRate} Hz.", nameof(sink));
        }

        // RTP encodes each frame before the write returns, so the converters' reused output buffers are safe.
        if (wanted.SampleRate == endpoint.SampleRate)
        {
            return new ChannelMixingAudioSink(sink, endpoint);
        }

        if (endpoint.ChannelCount > wanted.ChannelCount)
        {
            var resampling = new ResamplingAudioSink(sink, endpoint with { ChannelCount = wanted.ChannelCount }, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
            return new ChannelMixingAudioSink(resampling, endpoint);
        }

        if (endpoint.ChannelCount < wanted.ChannelCount)
        {
            var mixing = new ChannelMixingAudioSink(sink, wanted with { ChannelCount = endpoint.ChannelCount });
            return new ResamplingAudioSink(mixing, endpoint, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
        }

        return new ResamplingAudioSink(sink, endpoint, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
    }

    /// <summary>
    /// Delivers decoded frames to the endpoint in its format: frames in the endpoint's format pass through; stereo
    /// frames for a mono endpoint are mixed down before resampling, mono frames for a stereo endpoint are resampled
    /// before they are copied to both channels; a change of the incoming format restarts the resampler. One session
    /// writes at a time; after the first frames of a format it allocates nothing.
    /// </summary>
    private sealed class EndpointFormatSink : IAudioFrameViewSink
    {
        private readonly IAudioFrameViewSink endpoint;
        private readonly AudioFormat format;
        private readonly ChannelMixingViewSink channels;
        private readonly ResamplingFrameViewSink resampler;
        private AudioFormat? resampling;
        private byte[] mixed = [];

        public EndpointFormatSink(IAudioFrameViewSink endpoint, AudioFormat format, AudioResamplerQuality quality)
        {
            this.endpoint = endpoint;
            this.format = format;
            channels = new ChannelMixingViewSink(endpoint, format.ChannelCount);
            resampler = new ResamplingFrameViewSink(channels, format.SampleRate, quality);
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            AudioFormat actual = frame.Format;
            if (actual.SampleFormat != format.SampleFormat || !AudioChannelMixer.IsSupported(actual.ChannelCount, format.ChannelCount) ||
                frame.SamplesPerChannel < 0 || frame.Data.Length < frame.SamplesPerChannel * actual.ChannelCount * 2)
            {
                return false;
            }

            if (actual.SampleRate == format.SampleRate && actual.ChannelCount == format.ChannelCount)
            {
                resampling = null;
                return endpoint.TryWrite(frame);
            }

            if (actual.ChannelCount > format.ChannelCount)
            {
                // Stereo to a mono endpoint: mix down first, so the resampler runs on one channel.
                int bytes = frame.SamplesPerChannel * 2;
                if (mixed.Length < bytes)
                {
                    mixed = new byte[bytes];
                }

                AudioChannelMixer.Mix(frame.Data, actual.ChannelCount, mixed.AsSpan(0, bytes), format.ChannelCount, frame.SamplesPerChannel);
                var mono = new AudioFrameView(
                    mixed.AsSpan(0, bytes),
                    actual with { ChannelCount = format.ChannelCount },
                    frame.SamplesPerChannel,
                    frame.SequenceNumber,
                    frame.CaptureTime,
                    frame.ObservedAt,
                    frame.RecoveryKind,
                    frame.Flags);
                return WriteAtRate(mono);
            }

            // Mono to a stereo endpoint, or the endpoint's channel count at another rate: resample, then copy channels.
            return WriteAtRate(frame);
        }

        /// <summary>Writes a frame with the resampler's channel count, resampling it when its rate is not the endpoint's.</summary>
        private bool WriteAtRate(in AudioFrameView frame)
        {
            AudioFormat actual = frame.Format;
            if (actual.SampleRate == format.SampleRate)
            {
                resampling = null;
                return channels.TryWrite(frame);
            }

            if (resampling is not { } previous || previous.SampleRate != actual.SampleRate || previous.ChannelCount != actual.ChannelCount)
            {
                // A new pipeline or codec in another format: start a new stream in the resampler.
                resampler.Reset();
                resampling = actual;
            }

            return resampler.TryWrite(frame);
        }
    }

    /// <summary>Converts frame views between mono and stereo into one reused buffer, valid only during the target's write.</summary>
    private sealed class ChannelMixingViewSink(IAudioFrameViewSink target, int outputChannels) : IAudioFrameViewSink
    {
        private byte[] buffer = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            int inputChannels = frame.Format.ChannelCount;
            if (inputChannels == outputChannels)
            {
                return target.TryWrite(frame);
            }

            int samples = frame.SamplesPerChannel;
            int bytes = samples * outputChannels * 2;
            if (buffer.Length < bytes)
            {
                buffer = new byte[bytes];
            }

            AudioChannelMixer.Mix(frame.Data, inputChannels, buffer.AsSpan(0, bytes), outputChannels, samples);
            return target.TryWrite(new AudioFrameView(
                buffer.AsSpan(0, bytes),
                frame.Format with { ChannelCount = outputChannels },
                samples,
                frame.SequenceNumber,
                frame.CaptureTime,
                frame.ObservedAt,
                frame.RecoveryKind,
                frame.Flags));
        }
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
