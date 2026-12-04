#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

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

/// <summary>Options every call kind that carries audio over RTP shares.</summary>
public abstract record RtpAudioCallOptions : AudioCallOptions
{
    /// <summary>Gets the codecs to offer or accept, in preference order. PCMU by default.</summary>
    public IReadOnlyList<RtpAudioCodec> Codecs { get; init; } = [RtpAudioCodec.Pcmu()];

    /// <summary>Gets the local address to bind; any by default.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>
    /// Gets the UDP ports the call's media socket may use, such as the range a firewall opens, or
    /// null for a port the operating system picks. The call binds the first free port in the range;
    /// when every port is in use, creating the call fails with <see cref="AudioCallFailure.IceFailed"/>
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
    /// apart, and <see cref="AudioCall.ClearOutboundAudioAsync"/> drops what is still queued.
    /// </summary>
    public RtpPacingOptions? Pacing { get; init; } = new();

    /// <summary>
    /// Gets a value indicating whether the call offers and accepts RFC 4733 telephone events (DTMF), so digits
    /// travel as events beside the audio. On by default.
    /// </summary>
    public bool TelephoneEvents { get; init; } = true;

    /// <summary>Gets how the call sends and receives DTMF: RFC 4733 events, in-band tones, volume, gaps, and suppression.</summary>
    public RtpDtmfOptions Dtmf { get; init; } = new();

    /// <summary>
    /// Gets the resampler quality used when a media session decodes or encodes at another rate than the call's audio
    /// endpoints, such as a codec switch from 16 kHz to 8 kHz after a renegotiation.
    /// </summary>
    public AudioResamplerQuality ResamplerQuality { get; init; } = AudioResamplerQuality.Standard;
}

/// <summary>A call whose audio runs on an <see cref="RtpAudioSession"/>.</summary>
/// <remarks>
/// <para>
/// A call kind passes <see cref="TelephoneEventHandler"/>, <see cref="SessionAlertHandler"/>,
/// <see cref="SessionInboundAudioSink"/>, and <see cref="RtpAudioCallOptions.Dtmf"/> to the session it starts:
/// received RFC 4733 digits are then published to <see cref="AudioCall.ReadDtmfAsync"/> once each, at the end of the
/// key press with its duration, and a media timeout fails the call with <see cref="AudioCallFailure.MediaTimeout"/>
/// (<see cref="OnSessionAlert"/>, which a call kind that owns signaling overrides to answer a key expiry).
/// </para>
/// <para>
/// The call's audio endpoints (<see cref="AudioCall.InboundAudio"/>, <see cref="AudioCall.OutboundAudio"/>) outlive the
/// media sessions beneath them: <see cref="SetSession"/> may be called again with a replacement session (new keys,
/// a new codec, a new path), and <see cref="DetachSession"/> leaves the endpoints with no session. A session that
/// decodes or encodes at another rate or channel count than the endpoints is converted at the call's edge, so the
/// endpoint format never changes during a call: rates are resampled (<see cref="RtpAudioCallOptions.ResamplerQuality"/>),
/// stereo becomes mono by averaging the two channels, and mono becomes stereo by copying the one channel to both. The
/// resampler runs on the side with fewer channels.
/// </para>
/// <para>
/// <see cref="AudioCall.SendDtmfAsync"/> goes to <see cref="RtpAudioSession.SendDtmfAsync"/>: RFC 4733 events when
/// telephone-event is negotiated, else in-band tones on G.711 or L16 (<see cref="RtpDtmfOptions.Mode"/>).
/// </para>
/// <para>
/// With <see cref="AudioCallOptions.DetectInBandDtmf"/>, a <see cref="DtmfToneDetector"/> runs on the decoded inbound
/// audio and its digits are published with <see cref="DtmfSource.InBand"/>; a digit that also arrives as an RFC 4733
/// event within 200 ms is delivered once (<see cref="DtmfDeduplicator"/>), so an in-band digit is delivered 200 ms
/// after its tone ends.
/// </para>
/// </remarks>
public abstract class RtpAudioCall : AudioCall
{
    private readonly DtmfDeduplicator? deduplicator;
    private readonly Action<DtmfEvent>? deliver;
    private readonly ITimer? releaseTimer;
    private readonly AudioResamplerQuality resamplerQuality;
    private IAudioFrameViewSink? sessionInboundSink;
    private RtpAudioSession? session;

    /// <summary>Initializes the call.</summary>
    /// <param name="id">The call id.</param>
    /// <param name="direction">Which side placed the call.</param>
    /// <param name="identity">Who the call is between and the route that carries it.</param>
    /// <param name="options">The call options.</param>
    protected RtpAudioCall(string id, AudioCallDirection direction, AudioCallIdentity identity, RtpAudioCallOptions options)
        : base(id, direction, identity, options)
    {
        resamplerQuality = options.ResamplerQuality;
        TelephoneEventHandler = OnTelephoneEvent;
        SessionAlertHandler = OnSessionAlert;
        if (options.DetectInBandDtmf)
        {
            deduplicator = new DtmfDeduplicator();
            deliver = dtmf => PublishDtmf(dtmf);
            releaseTimer = TimeProvider.System.CreateTimer(static state => ((RtpAudioCall)state!).ReleaseHeldDigits(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Gets the handler for <see cref="RtpAudioSessionOptions.TelephoneEventReceived"/>: it publishes each completed
    /// event as a <see cref="DtmfEvent"/> from <see cref="DtmfSource.Rfc4733"/> with its start time and duration.
    /// </summary>
    protected Action<RtpTelephoneEventObservation> TelephoneEventHandler { get; }

    /// <summary>Gets the handler for <see cref="RtpAudioSessionOptions.Alert"/>; it calls <see cref="OnSessionAlert"/>.</summary>
    protected Action<RtpSessionAlert> SessionAlertHandler { get; }

    /// <summary>Gets the running media session once connected, for anything the call does not expose.</summary>
    public RtpAudioSession? Session => Volatile.Read(ref session);

    /// <inheritdoc />
    public override AudioCallStatistics Statistics => Session is { } running
        ? new AudioCallStatistics(running.ReceivedRtpPackets, running.DroppedRtpPackets, running.RoundTripTime)
        : default;

    /// <summary>Gets a value indicating whether the running session can send DTMF (<see cref="RtpAudioSession.CanSendDtmf"/>).</summary>
    public override bool CanSendDtmf => Session?.CanSendDtmf ?? false;

    /// <summary>
    /// Gets the sink to pass as <see cref="RtpAudioSessionOptions.InboundAudioSink"/>: <see cref="AudioCall.InboundAudio"/>'s
    /// sink, through the in-band DTMF detector when <see cref="AudioCallOptions.DetectInBandDtmf"/> is on. Null when the
    /// call does not receive. Read it after the audio endpoints exist.
    /// </summary>
    /// <remarks>
    /// The same sink serves every session of the call, one session at a time, including a replacement session that
    /// decodes at another rate or channel count: frames at a rate other than the endpoint's are resampled to it, mono
    /// and stereo frames are converted to the endpoint's channel count, and a change of the incoming format restarts
    /// the resampler. Frames with more than two channels, or at a rate the resampler does not support, are dropped.
    /// </remarks>
    protected IAudioFrameViewSink? SessionInboundAudioSink
    {
        get
        {
            if (sessionInboundSink is not null)
            {
                return sessionInboundSink;
            }

            if (InboundFrameSink is not { } inner || AudioEndpointFormat is not { } format)
            {
                return null;
            }

            IAudioFrameViewSink endpoint = deduplicator is null ? inner : new InBandDtmfSink(this, inner);
            return sessionInboundSink = new EndpointFormatSink(endpoint, format, resamplerQuality);
        }
    }

    /// <summary>
    /// Checks the media options up front, where a bad value is the caller's mistake rather than a failed connection
    /// later: jitter buffer, pacing, and DTMF.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    protected static void ValidateMediaOptions(RtpAudioCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.JitterBuffer?.Validate();
        if (options.Pacing is { } pacing)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pacing.MaxQueuedDuration, TimeSpan.Zero, "options.Pacing.MaxQueuedDuration");
        }

        ArgumentNullException.ThrowIfNull(options.Dtmf, "options.Dtmf");
        options.Dtmf.Validate();
    }

    /// <inheritdoc />
    protected override ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        Session is { } running
            ? running.SendDtmfAsync(digits, toneDuration, cancellationToken)
            : throw new AudioCallException(AudioCallFailure.InvalidState, "DTMF can be sent only while the call's media runs.");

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
    /// message) to <see cref="AudioCall.ReadDtmfAsync"/>: at once, and, with <see cref="AudioCallOptions.DetectInBandDtmf"/>,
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
    /// Handles a session alert. A <see cref="RtpSessionAlert.MediaTimeout"/> fails the call with
    /// <see cref="AudioCallFailure.MediaTimeout"/>; a <see cref="RtpSessionAlert.KeyExpired"/> is left to the call kind
    /// that negotiates keys, which overrides this to renew them. It runs on the session's media loop and must not block.
    /// </summary>
    /// <param name="alert">The alert.</param>
    protected virtual void OnSessionAlert(RtpSessionAlert alert)
    {
        if (alert == RtpSessionAlert.MediaTimeout && !IsClosing)
        {
            Fail(AudioCallFailure.MediaTimeout, "No media arrived from the peer within the media timeout.");
        }
    }

    /// <summary>
    /// Sets the running session and sends <see cref="AudioCall.OutboundAudio"/> to it once the outbound path is open
    /// (<see cref="AudioCall.OpenOutbound"/>). Call it again with a replacement session to re-attach the same audio
    /// endpoints to it; they are never recreated. When the session encodes at another rate or channel count than the
    /// endpoints, the outbound audio is converted to it. <see cref="AudioCall.Playback"/> follows the session's sent position
    /// (<see cref="AudioPlaybackAccuracy.Sent"/>); a replacement session continues the timeline from what had been sent.
    /// </summary>
    /// <param name="running">The session; it sends mono or stereo at a rate the resampler supports.</param>
    /// <exception cref="ArgumentException">The session sends a channel count or a rate the call's endpoints cannot be converted to.</exception>
    protected void SetSession(RtpAudioSession running)
    {
        ArgumentNullException.ThrowIfNull(running);
        IAudioSink? target = AdaptOutbound(running.OutboundAudio);
        Volatile.Write(ref session, running);

        // The session's sink tracks playback even when a conversion wraps it.
        AttachOutbound(target, running.OutboundAudio as IAudioPlaybackTracker);
    }

    /// <summary>
    /// Leaves the audio endpoints with no session, such as when the media is released before a replacement exists:
    /// outbound frames are dropped and <see cref="Session"/> is null until the next <see cref="SetSession"/>. The
    /// session is not disposed; its owner disposes it.
    /// </summary>
    /// <returns>The session that was attached, or null.</returns>
    protected RtpAudioSession? DetachSession()
    {
        AttachOutbound(null);
        return Interlocked.Exchange(ref session, null);
    }

    /// <summary>
    /// Puts the conversions between the outbound endpoint and a session sink in another format: channel mixing on the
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
            throw new ArgumentException($"The session sends {wanted.ChannelCount} channel(s) but the call's audio has {endpoint.ChannelCount}; only mono and stereo convert.", nameof(sink));
        }

        int channels = Math.Min(endpoint.ChannelCount, wanted.ChannelCount);
        if (wanted.SampleRate != endpoint.SampleRate && !AudioResampler.IsSupported(endpoint.SampleRate, wanted.SampleRate, channels))
        {
            throw new ArgumentException($"The call's audio at {endpoint.SampleRate} Hz cannot be resampled to the session's {wanted.SampleRate} Hz.", nameof(sink));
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
                // A new session or codec in another format: start a new stream in the resampler.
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
    /// It runs on the session's media loop; after the first frame it allocates nothing.
    /// </summary>
    private sealed class InBandDtmfSink(RtpAudioCall call, IAudioFrameViewSink inner) : IAudioFrameViewSink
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

/// <summary>
/// Gives an <see cref="RtpAudioSession"/> its packet protection. Plain RTP needs none; SRTP needs
/// keys, from a DTLS handshake on the path or from signaling (SDES).
/// </summary>
public interface IRtpKeying
{
    /// <summary>
    /// Establishes packet protection. <paramref name="keyingPath"/> receives only DTLS-class
    /// datagrams (RFC 7983); keying that does not handshake ignores it.
    /// </summary>
    /// <exception cref="AudioCallException">Keying failed; a DTLS handshake reports <see cref="AudioCallFailure.DtlsFailed"/>.</exception>
    ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken);
}

/// <summary>Ready-made <see cref="IRtpKeying"/>.</summary>
public static partial class RtpKeying
{
    /// <summary>Gets keying for plain, unprotected RTP and RTCP.</summary>
    public static IRtpKeying None { get; } = new NoKeying();

    /// <summary>
    /// Gets keying for a path whose owner protects and unprotects every packet, such as a stream of a bundled WebRTC peer
    /// connection (an <see cref="IRtpStreamPath"/>): the session sends and receives plaintext, runs no handshake, and
    /// treats every packet it receives as authenticated, since the path delivers only packets that passed SRTP.
    /// </summary>
    /// <remarks>The session's <see cref="RtpAudioSessionOptions.Path"/> must be an <see cref="IRtpStreamPath"/>.</remarks>
    public static IRtpKeying ProtectedByPath { get; } = new PathKeying();

    /// <summary>Plaintext at the session; the path applies SRTP.</summary>
    private sealed class PathKeying : IRtpKeying
    {
        public ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IPacketProtectorFactory>((NoKeying)None);
        }
    }

    private sealed class NoKeying : IRtpKeying, IPacketProtectorFactory, IPacketProtector
    {
        public int MaximumExpansionBytes => 0;

        public ValueTask<IPacketProtectorFactory> EstablishAsync(IDatagramPath keyingPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IPacketProtectorFactory>(this);
        }

        public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc) => this;

        public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }

        public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
        {
            outputLength = inputLength;
            return PacketProtectionStatus.Success;
        }
    }
}
