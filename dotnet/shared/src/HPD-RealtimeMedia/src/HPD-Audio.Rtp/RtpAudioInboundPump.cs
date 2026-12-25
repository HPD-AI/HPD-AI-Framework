#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

/// <summary>
/// Classifies RTP audio inbound processing results without exceptions for packet flow.
/// </summary>
internal enum RtpAudioInboundStatus
{
    /// <summary>The packet was accepted and decoded.</summary>
    Success = 0,

    /// <summary>The packet protector rejected the protected packet.</summary>
    PacketProtectionFailed = 1,

    /// <summary>The packet was not valid RTP audio.</summary>
    InvalidRtpPacket = 2,

    /// <summary>The RTP payload type was not present in the audio payload map.</summary>
    UnknownPayloadType = 3,

    /// <summary>The resolved RTP audio format cannot be decoded by this pump.</summary>
    UnsupportedFormat = 4,

    /// <summary>The configured decoder rejected the access unit.</summary>
    DecodeFailed = 5,

    /// <summary>The downstream PCM sink could not accept decoded output.</summary>
    SinkBackpressure = 6
}

/// <summary>
/// Moves one inbound RTP or SRTP audio packet through unprotect, RTP parse, payload-map resolution, and realtime decode.
/// </summary>
/// <remarks>
/// The pump is not thread-safe; its owner serializes every call. Packets of a payload type the map does
/// not carry are rejected with <see cref="RtpAudioInboundStatus.UnknownPayloadType"/>, so a stream that
/// mixes audio with telephone events or comfort noise needs a caller that classifies packets first, as
/// <see cref="AudioPipeline"/> does.
/// </remarks>
internal sealed class RtpAudioInboundPump
{
    private readonly IPacketProtector? rtpProtector;
    private IRtpAudioFormatMap formatMap;
    private readonly IRealtimeAudioDecoder decoder;
    private readonly IAudioFrameViewSink sink;
    private bool hasPreviousPacket;
    private uint previousSsrc;
    private uint previousTimestamp;
    private TimeSpan previousDuration;
    private ulong formatMapVersion;
    private readonly FlaggingSink flaggingSink;
    private byte[] silence = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="RtpAudioInboundPump"/> class.
    /// </summary>
    /// <param name="rtpProtector">
    /// The protector that unprotects each packet in place, or null for packets that arrive already in the clear
    /// (plain RTP, or a caller that unprotected them).
    /// </param>
    /// <param name="formatMap">The payload map packets are resolved with.</param>
    /// <param name="decoder">The decoder; its output format must match the mapped codecs' sample rate and channels.</param>
    /// <param name="sink">Receives decoded frames.</param>
    public RtpAudioInboundPump(
        IPacketProtector? rtpProtector,
        IRtpAudioFormatMap formatMap,
        IRealtimeAudioDecoder decoder,
        IAudioFrameViewSink sink)
    {
        this.rtpProtector = rtpProtector;
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
        this.decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        formatMapVersion = formatMap.Version;
        flaggingSink = new FlaggingSink(sink);
    }

    /// <summary>
    /// Switches to a renegotiated payload map. The SRTP protector, and with it the rollover
    /// counter, carries on; duration tracking restarts at the next packet.
    /// </summary>
    public void UpdateFormatMap(IRtpAudioFormatMap formatMap)
    {
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
    }

    /// <summary>
    /// Unprotects (when the pump has a protector) and decodes one complete inbound RTP packet in place.
    /// </summary>
    public RtpAudioInboundStatus ProcessPacket(Span<byte> packet, int inputLength)
    {
        RtpAudioInboundStatus status = TryAccept(packet, inputLength, out RtpHeader header, out ReadOnlySpan<byte> payload, out RtpAudioFormatBinding binding);
        if (status != RtpAudioInboundStatus.Success)
        {
            return status;
        }

        return DecodeAccepted(header, payload, binding);
    }

    /// <summary>Gets the decoder's output format.</summary>
    internal AudioFormat OutputFormat => decoder.OutputFormat;

    /// <summary>
    /// Forgets the previous packet's timestamp, so the next packet's duration comes from its payload type's
    /// packet time rather than from a timestamp delta across a pause in which another decoder played.
    /// </summary>
    internal void ResetTimeline()
    {
        hasPreviousPacket = false;
        previousSsrc = 0;
        previousTimestamp = 0;
        previousDuration = TimeSpan.Zero;
    }

    /// <summary>
    /// Checks that a clear-text packet's payload type maps to a format this pump decodes, without decoding.
    /// </summary>
    internal RtpAudioInboundStatus CheckFormat(byte payloadType, out RtpAudioFormatBinding binding)
    {
        if (payloadType > 127 || !formatMap.TryGetFormat(payloadType, out binding))
        {
            binding = default;
            return RtpAudioInboundStatus.UnknownPayloadType;
        }

        return IsFormatUsable(binding.EncodedFormat) && FormatsMatch(decoder.OutputFormat, binding.EncodedFormat)
            ? RtpAudioInboundStatus.Success
            : RtpAudioInboundStatus.UnsupportedFormat;
    }

    /// <summary>
    /// Decodes one accepted clear-text packet into the sink at once (no jitter buffer), its duration taken from
    /// the timestamp delta to the previous packet or its payload type's packet time.
    /// </summary>
    internal RtpAudioInboundStatus DecodeAccepted(
        in RtpHeader header,
        ReadOnlySpan<byte> payload,
        in RtpAudioFormatBinding binding,
        TimeSpan? captureTime = null,
        AudioFrameFlags flags = AudioFrameFlags.None)
    {
        if (formatMap.Version != formatMapVersion)
        {
            formatMapVersion = formatMap.Version;
            ResetTimeline();
        }

        TimeSpan duration = ResolveDuration(header, binding);
        if (duration <= TimeSpan.Zero)
        {
            return RtpAudioInboundStatus.InvalidRtpPacket;
        }

        RtpAudioInboundStatus status = DecodeFlagged(DecodeMode.Primary, payload, binding.EncodedFormat, duration, header.Timestamp, header.SequenceNumber, flags, captureTime);
        if (status != RtpAudioInboundStatus.Success)
        {
            return status;
        }

        hasPreviousPacket = true;
        previousSsrc = header.Ssrc;
        previousTimestamp = header.Timestamp;
        previousDuration = duration;
        return RtpAudioInboundStatus.Success;
    }

    /// <summary>Gets the decoder's loss-recovery capabilities.</summary>
    internal AudioDecoderCapabilities Capabilities => decoder.Capabilities;

    /// <summary>
    /// Unprotects one packet in place, parses it, and resolves its payload type, without decoding.
    /// The payload refers to <paramref name="packet"/>.
    /// </summary>
    internal RtpAudioInboundStatus TryAccept(
        Span<byte> packet,
        int inputLength,
        out RtpHeader header,
        out ReadOnlySpan<byte> payload,
        out RtpAudioFormatBinding binding)
    {
        header = default;
        payload = default;
        binding = default;
        if ((uint)inputLength > (uint)packet.Length)
        {
            return RtpAudioInboundStatus.InvalidRtpPacket;
        }

        if (formatMap.Version != formatMapVersion)
        {
            formatMapVersion = formatMap.Version;
            ResetTimeline();
        }

        int unprotectedLength = inputLength;
        if (rtpProtector is not null &&
            rtpProtector.Unprotect(packet, inputLength, out unprotectedLength) != PacketProtectionStatus.Success)
        {
            return RtpAudioInboundStatus.PacketProtectionFailed;
        }

        RtpPacketStatus rtpStatus = RtpPacketReader.TryParse(packet[..unprotectedLength], out RtpPacketView view);
        if (rtpStatus != RtpPacketStatus.Success)
        {
            return RtpAudioInboundStatus.InvalidRtpPacket;
        }

        if (view.Header.PayloadType > 127 ||
            !formatMap.TryGetFormat(view.Header.PayloadType, out binding))
        {
            return RtpAudioInboundStatus.UnknownPayloadType;
        }

        if (!IsFormatUsable(binding.EncodedFormat) ||
            !FormatsMatch(decoder.OutputFormat, binding.EncodedFormat))
        {
            return RtpAudioInboundStatus.UnsupportedFormat;
        }

        header = view.Header;
        payload = view.Payload;
        return RtpAudioInboundStatus.Success;
    }

    /// <summary>Decodes one accepted payload of <paramref name="duration"/> into the sink (a jitter buffer's playout step).</summary>
    internal RtpAudioInboundStatus Decode(
        ReadOnlySpan<byte> payload,
        in RtpHeader header,
        in RtpAudioFormatBinding binding,
        TimeSpan duration,
        AudioFrameFlags flags = AudioFrameFlags.None,
        TimeSpan? captureTime = null) =>
        DecodeFlagged(DecodeMode.Primary, payload, binding.EncodedFormat, duration, header.Timestamp, header.SequenceNumber, flags, captureTime);

    /// <summary>
    /// Decodes one payload into a sink that keeps nothing, so a stateful decoder stays in step with a
    /// packet that is not played.
    /// </summary>
    internal RtpAudioInboundStatus DecodeDiscarded(ReadOnlySpan<byte> payload, in RtpHeader header, in RtpAudioFormatBinding binding, TimeSpan duration) =>
        DecodeCore(DecodeMode.Primary, payload, binding.EncodedFormat, duration, header.Timestamp, header.SequenceNumber, DiscardSink.Instance);

    /// <summary>
    /// Produces audio for a frame that has no packet: recovered from <paramref name="nextPayload"/>'s
    /// in-band FEC when the decoder supports it and FEC was negotiated, else concealed when the decoder
    /// conceals, else silence.
    /// </summary>
    /// <param name="recoveredFromFec">True when the frame was recovered with FEC.</param>
    internal RtpAudioInboundStatus Conceal(
        in RtpAudioFormatBinding binding,
        TimeSpan duration,
        ReadOnlySpan<byte> nextPayload,
        AudioFrameFlags flags,
        out bool recoveredFromFec,
        TimeSpan? captureTime = null)
    {
        recoveredFromFec = false;
        AudioDecoderCapabilities capabilities = decoder.Capabilities;
        if (!nextPayload.IsEmpty &&
            (capabilities & AudioDecoderCapabilities.ForwardErrorCorrection) != 0 &&
            IsInBandFecNegotiated(binding.EncodedFormat))
        {
            RtpAudioInboundStatus fec = DecodeFlagged(DecodeMode.RecoverPreviousFromFec, nextPayload, binding.EncodedFormat, duration, null, null, flags, captureTime);
            if (fec == RtpAudioInboundStatus.Success)
            {
                recoveredFromFec = true;
                return fec;
            }

            if (fec == RtpAudioInboundStatus.SinkBackpressure)
            {
                return fec;
            }
        }

        if ((capabilities & AudioDecoderCapabilities.ConcealLoss) != 0)
        {
            return DecodeFlagged(DecodeMode.ConcealLoss, ReadOnlySpan<byte>.Empty, binding.EncodedFormat, duration, null, null, flags, captureTime);
        }

        return WriteSilence(duration, flags, captureTime);
    }

    /// <summary>
    /// Produces audio for a frame inside a transmission gap: the decoder's concealment when it has
    /// one (it fades to silence, so a real pause still ends silent while a packet held up mid-speech
    /// does not click), else silence.
    /// </summary>
    internal RtpAudioInboundStatus PlayGap(in RtpAudioFormatBinding binding, TimeSpan duration, AudioFrameFlags flags, TimeSpan? captureTime = null)
    {
        if ((decoder.Capabilities & AudioDecoderCapabilities.ConcealLoss) != 0)
        {
            return DecodeFlagged(DecodeMode.ConcealLoss, ReadOnlySpan<byte>.Empty, binding.EncodedFormat, duration, null, null, flags, captureTime);
        }

        return WriteSilence(duration, flags, captureTime);
    }

    /// <summary>Writes <paramref name="duration"/> of digital silence in the decoder's output format.</summary>
    internal RtpAudioInboundStatus WriteSilence(TimeSpan duration, AudioFrameFlags flags = AudioFrameFlags.None, TimeSpan? captureTime = null)
    {
        AudioFormat format = decoder.OutputFormat;
        int samples = (int)Math.Round(duration.TotalSeconds * format.SampleRate);
        if (samples <= 0)
        {
            return RtpAudioInboundStatus.InvalidRtpPacket;
        }

        int bytes = samples * format.ChannelCount * 2;
        if (silence.Length < bytes)
        {
            silence = new byte[bytes];
        }

        var frame = new AudioFrameView(silence.AsSpan(0, bytes), format, samples, captureTime: captureTime, flags: flags);
        return sink.TryWrite(frame) ? RtpAudioInboundStatus.Success : RtpAudioInboundStatus.SinkBackpressure;
    }

    private RtpAudioInboundStatus DecodeFlagged(
        DecodeMode mode,
        ReadOnlySpan<byte> payload,
        in EncodedAudioFormat format,
        TimeSpan duration,
        uint? timestamp,
        ushort? sequenceNumber,
        AudioFrameFlags flags,
        TimeSpan? captureTime)
    {
        if (flags == AudioFrameFlags.None && captureTime is null)
        {
            return DecodeCore(mode, payload, format, duration, timestamp, sequenceNumber, sink);
        }

        flaggingSink.Flags = flags;
        flaggingSink.CaptureTime = captureTime;
        try
        {
            return DecodeCore(mode, payload, format, duration, timestamp, sequenceNumber, flaggingSink);
        }
        finally
        {
            flaggingSink.Flags = AudioFrameFlags.None;
            flaggingSink.CaptureTime = null;
        }
    }

    private RtpAudioInboundStatus DecodeCore(
        DecodeMode mode,
        ReadOnlySpan<byte> payload,
        in EncodedAudioFormat format,
        TimeSpan duration,
        uint? timestamp,
        ushort? sequenceNumber,
        IAudioFrameViewSink target)
    {
        var input = new AudioDecodeInputView(
            format,
            duration,
            mode,
            payload,
            timestamp,
            sequenceNumber,
            inBandFecNegotiated: mode == DecodeMode.RecoverPreviousFromFec);

        AudioCodecStatus decodeStatus = decoder.Decode(input, target);
        if (decodeStatus == AudioCodecStatus.SinkBackpressure)
        {
            return RtpAudioInboundStatus.SinkBackpressure;
        }

        return decodeStatus == AudioCodecStatus.Success ? RtpAudioInboundStatus.Success : RtpAudioInboundStatus.DecodeFailed;
    }

    private static bool IsInBandFecNegotiated(in EncodedAudioFormat format) =>
        format.Parameters is { } parameters &&
        parameters.TryGet(EncodedAudioParameter.OpusUseInBandFec, out EncodedAudioFormatParameter value) &&
        value.BooleanValue;

    private TimeSpan ResolveDuration(in RtpHeader header, in RtpAudioFormatBinding binding)
    {
        TimeSpan duration = binding.DefaultPacketTime ?? TimeSpan.Zero;
        if (hasPreviousPacket && header.Ssrc == previousSsrc && header.Timestamp != previousTimestamp)
        {
            int clockRate = binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;
            uint timestampDelta = header.Timestamp - previousTimestamp;
            duration = TimeSpan.FromSeconds((double)timestampDelta / clockRate);
        }

        if (duration == TimeSpan.Zero)
        {
            duration = previousDuration;
        }

        // The first packet of a stream has no timestamp delta. Without a negotiated ptime, use the
        // 20 ms default (RFC 7587 section 7 for Opus; RFC 3551 section 4.5 for G.711) rather than
        // dropping it.
        if (duration == TimeSpan.Zero)
        {
            duration = TimeSpan.FromMilliseconds(20);
        }

        return duration;
    }

    private static bool IsFormatUsable(in EncodedAudioFormat format)
    {
        return format.SampleRate > 0 &&
            format.ChannelCount > 0 &&
            (format.RtpClockRate ?? format.SampleRate) > 0;
    }

    private static bool FormatsMatch(in AudioFormat outputFormat, in EncodedAudioFormat encodedFormat)
    {
        return outputFormat.SampleFormat == AudioSampleFormat.Pcm16 &&
            outputFormat.SampleRate == encodedFormat.SampleRate &&
            outputFormat.ChannelCount == encodedFormat.ChannelCount;
    }

    /// <summary>
    /// Adds frame flags, such as a discontinuity, and the capture time to every frame it forwards. A payload decoded into several
    /// frames gives each the time of its own first sample.
    /// </summary>
    private sealed class FlaggingSink(IAudioFrameViewSink inner) : IAudioFrameViewSink
    {
        public AudioFrameFlags Flags { get; set; }

        public TimeSpan? CaptureTime { get; set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            TimeSpan? captureTime = CaptureTime ?? frame.CaptureTime;
            if (CaptureTime is { } first)
            {
                CaptureTime = first + frame.Duration;
            }

            return inner.TryWrite(new AudioFrameView(
                frame.Data,
                frame.Format,
                frame.SamplesPerChannel,
                frame.SequenceNumber,
                captureTime,
                frame.ObservedAt,
                frame.RecoveryKind,
                frame.Flags | Flags));
        }
    }

    /// <summary>Accepts and drops every frame.</summary>
    private sealed class DiscardSink : IAudioFrameViewSink
    {
        public static readonly DiscardSink Instance = new();

        public bool TryWrite(in AudioFrameView frame) => true;
    }
}
