#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;

namespace HPD.Audio.Rtp;

/// <summary>
/// Classifies RTP audio outbound processing results without exceptions for packet flow.
/// </summary>
internal enum RtpAudioOutboundStatus
{
    /// <summary>The frame was accepted and any produced packets were written.</summary>
    Success = 0,

    /// <summary>The RTP payload map changed and the caller must create a new pump or packet boundary.</summary>
    FormatMapChanged = 1,

    /// <summary>The configured encoder output does not match the payload type binding, or the sender did not negotiate the payload type.</summary>
    UnsupportedFormat = 2,

    /// <summary>The source frame was invalid for the configured encoder.</summary>
    InvalidFrame = 3,

    /// <summary>The configured encoder rejected the frame.</summary>
    EncodeFailed = 4,

    /// <summary>The encoded payload is larger than the sender takes (<see cref="RtpSender.MaxPayloadSize"/>).</summary>
    DestinationTooSmall = 5,

    /// <summary>The sender refused the payload: it was removed, its transport ended, or nothing is negotiated for it.</summary>
    SenderRefused = 6,

    /// <summary>The encoded-unit sink could not accept output (the scheduling queue is full).</summary>
    SinkBackpressure = 7
}

/// <summary>
/// Moves one outbound PCM frame through realtime encode and into the <see cref="RtpSender"/>, which writes the RTP header
/// (its SSRC, its sequence numbers, the negotiated payload type) and hands the packet to the transport. The pump owns the audio
/// timeline: the RTP timestamps and the marker bits.
/// </summary>
internal sealed class RtpAudioOutboundPump
{
    private readonly IRealtimeAudioEncoder encoder;
    private IRtpAudioFormatMap formatMap;
    private readonly RtpSender sender;
    private readonly byte payloadType;
    private readonly EncodedSink encodedSink;
    private ulong formatMapVersion;
    private uint nextTimestamp;
    private uint lastTimestamp;
    private int lastClockRate;
    private bool markNext;
    private RtpAudioLevel measuredLevel;
    private byte[] staging = new byte[1500];

    /// <summary>
    /// Initializes a new instance of the <see cref="RtpAudioOutboundPump"/> class.
    /// </summary>
    public RtpAudioOutboundPump(
        IRealtimeAudioEncoder encoder,
        IRtpAudioFormatMap formatMap,
        RtpSender sender,
        byte payloadType,
        uint initialTimestamp = 0)
    {
        this.encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
        this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
        this.payloadType = payloadType;
        nextTimestamp = initialTimestamp;
        formatMapVersion = formatMap.Version;
        encodedSink = new EncodedSink(this);
    }

    /// <summary>Gets the RTP clock rate of the last packet sent, or 0 before the first one.</summary>
    internal int LastClockRate => lastClockRate;

    /// <summary>Gets the RTP timestamp of the last packet sent (the audio timeline's, for packets of events).</summary>
    internal uint LastTimestamp => lastTimestamp;

    /// <summary>
    /// Gets or sets the RTP timestamp the next audio packet carries. Audio packets advance it by their duration;
    /// telephone-event and comfort-noise packets (<see cref="WriteEventPacket"/>) do not, so the sender sets it after
    /// an event to where the audio timeline continues (pjmedia <c>stream.c:1183-1190</c>).
    /// </summary>
    internal uint NextTimestamp
    {
        get => nextTimestamp;
        set => nextTimestamp = value;
    }

    /// <summary>Gets the payload type audio is sent with.</summary>
    internal byte PayloadType => payloadType;

    /// <summary>
    /// Gets whether each frame's RFC 6464 audio level is measured before it is encoded and handed to the sender with the packets
    /// of that frame: when the sender's negotiated header extensions carry it.
    /// </summary>
    internal bool MeasuresAudioLevel => sender.SendsAudioLevel;

    /// <summary>Gets the level of the frame encoded last, or <see cref="RtpAudioLevel.None"/> when levels are not measured.</summary>
    internal RtpAudioLevel MeasuredLevel => measuredLevel;

    /// <summary>Gets the largest payload the sender takes now.</summary>
    internal int MaxPayloadSize => sender.MaxPayloadSize;

    /// <summary>
    /// Sets the marker bit on the next audio packet <see cref="ProcessFrame"/> writes: the first packet of a
    /// talkspurt (RFC 3551 section 4.1).
    /// </summary>
    internal void MarkNextPacket() => markNext = true;

    /// <summary>
    /// Switches to a renegotiated payload map. The sender's SSRC and sequence numbers, and the timestamps, carry on, so the
    /// receiver sees one continuous stream.
    /// </summary>
    internal void UpdateFormatMap(IRtpAudioFormatMap formatMap)
    {
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
        formatMapVersion = formatMap.Version;
    }

    /// <summary>
    /// Encodes one outbound PCM frame and sends the packets it produces.
    /// </summary>
    internal RtpAudioOutboundStatus ProcessFrame(in AudioFrameView frame)
    {
        if (formatMap.Version != formatMapVersion)
        {
            return RtpAudioOutboundStatus.FormatMapChanged;
        }

        if (payloadType > 127 ||
            !formatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding) ||
            !FormatsMatch(encoder.OutputFormat, binding.EncodedFormat))
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        if (!FormatsMatch(frame.Format, encoder.InputFormat) || frame.Data.IsEmpty || frame.SamplesPerChannel <= 0)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        Measure(frame);
        encodedSink.Reset(binding);
        AudioCodecStatus encodeStatus = encoder.Encode(frame, encodedSink);
        if (encodedSink.Status != RtpAudioOutboundStatus.Success)
        {
            return encodedSink.Status;
        }

        if (encodeStatus == AudioCodecStatus.SinkBackpressure)
        {
            return RtpAudioOutboundStatus.SinkBackpressure;
        }

        if (encodeStatus is AudioCodecStatus.InvalidInput or AudioCodecStatus.UnsupportedFormat)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        if (encodeStatus != AudioCodecStatus.Success)
        {
            return RtpAudioOutboundStatus.EncodeFailed;
        }

        return encodedSink.Status;
    }

    /// <summary>Gets the RTP clock rate of the sending payload type, or 0 when the map does not carry it.</summary>
    internal int ClockRate =>
        payloadType <= 127 && formatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding)
            ? binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate
            : 0;

    /// <summary>
    /// Encodes one PCM frame and hands each encoded access unit to <paramref name="encoded"/> without
    /// packetizing it; <see cref="WritePayload"/> sends them later.
    /// </summary>
    internal RtpAudioOutboundStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink encoded)
    {
        if (formatMap.Version != formatMapVersion)
        {
            return RtpAudioOutboundStatus.FormatMapChanged;
        }

        if (payloadType > 127 ||
            !formatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding) ||
            !FormatsMatch(encoder.OutputFormat, binding.EncodedFormat))
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        if (!FormatsMatch(frame.Format, encoder.InputFormat) || frame.Data.IsEmpty || frame.SamplesPerChannel <= 0)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        Measure(frame);
        AudioCodecStatus encodeStatus = encoder.Encode(frame, encoded);
        return encodeStatus switch
        {
            AudioCodecStatus.Success => RtpAudioOutboundStatus.Success,
            AudioCodecStatus.SinkBackpressure => RtpAudioOutboundStatus.SinkBackpressure,
            AudioCodecStatus.InvalidInput or AudioCodecStatus.UnsupportedFormat => RtpAudioOutboundStatus.InvalidFrame,
            _ => RtpAudioOutboundStatus.EncodeFailed
        };
    }

    /// <summary>
    /// Packetizes, protects, and writes one encoded access unit with the next sequence number.
    /// </summary>
    /// <param name="payload">The encoded access unit.</param>
    /// <param name="durationUnits">Its duration in RTP timestamp units; the timestamp after it advances by this much.</param>
    /// <param name="marker">The RTP marker bit: true on the first packet of a talkspurt (RFC 3551 section 4.1).</param>
    /// <param name="timestampJump">RTP timestamp units of silence to skip before this packet.</param>
    /// <param name="audioLevel">The audio level of the PCM the unit was encoded from, or <see cref="RtpAudioLevel.None"/>.</param>
    internal RtpAudioOutboundStatus WritePayload(
        ReadOnlySpan<byte> payload,
        uint durationUnits,
        bool marker,
        uint timestampJump,
        RtpAudioLevel audioLevel = default)
    {
        if (formatMap.Version != formatMapVersion)
        {
            return RtpAudioOutboundStatus.FormatMapChanged;
        }

        if (payloadType > 127 || !formatMap.TryGetFormat(payloadType, out RtpAudioFormatBinding binding))
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        if (durationUnits == 0)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        uint timestamp = unchecked(nextTimestamp + timestampJump);
        return WritePacket(payloadType, payload, timestamp, durationUnits, marker, ClockRateOf(binding), audioLevel);
    }

    /// <summary>
    /// Writes one auxiliary packet of the audio stream, such as an RFC 4733 telephone event or an RFC 3389 comfort-noise
    /// packet: the same SSRC and the next sequence number (the sender's), but its own payload type and timestamp. The audio timeline (<see cref="NextTimestamp"/>) does not move.
    /// </summary>
    /// <param name="payloadType">The payload type, 0-127.</param>
    /// <param name="payload">The payload.</param>
    /// <param name="timestamp">The packet's RTP timestamp, such as the event's start.</param>
    /// <param name="marker">The RTP marker bit: set on the first packet of an event (RFC 4733 section 2.5.1.2).</param>
    /// <param name="timelineTimestamp">
    /// The audio timeline position of the packet's slot. Sender Reports extrapolate from it rather than from an event
    /// packet's start timestamp, which stays fixed while the event lasts.
    /// </param>
    internal RtpAudioOutboundStatus WriteEventPacket(
        byte payloadType,
        ReadOnlySpan<byte> payload,
        uint timestamp,
        bool marker,
        uint timelineTimestamp)
    {
        if (payloadType > 127)
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        uint next = nextTimestamp;
        RtpAudioOutboundStatus status = WritePacket(payloadType, payload, timestamp, 0, marker, ClockRate, RtpAudioLevel.None);
        nextTimestamp = next;
        if (status == RtpAudioOutboundStatus.Success)
        {
            lastTimestamp = timelineTimestamp;
        }

        return status;
    }

    /// <summary>Converts an access unit's duration to RTP timestamp units at the sending clock rate.</summary>
    internal static bool TryGetTimestampUnits(TimeSpan duration, in EncodedAudioFormat format, out uint timestampUnits) =>
        TryConvertDurationToTimestampUnits(duration, format, out timestampUnits);

    private RtpAudioOutboundStatus WriteEncodedFrame(in EncodedAudioFrameView frame, in RtpAudioFormatBinding binding)
    {
        if (!FormatsMatch(frame.Format, binding.EncodedFormat))
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        TimeSpan duration = frame.Duration;
        if (duration <= TimeSpan.Zero)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        if (!TryConvertDurationToTimestampUnits(duration, binding.EncodedFormat, out uint timestampUnits))
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        uint timestamp = frame.RtpTimestamp ?? nextTimestamp;
        bool marker = markNext;
        RtpAudioOutboundStatus status = WritePacket(payloadType, frame.Data, timestamp, timestampUnits, marker, ClockRateOf(binding), measuredLevel);
        if (status == RtpAudioOutboundStatus.Success)
        {
            markNext = false;
        }

        return status;
    }

    private RtpAudioOutboundStatus WritePacket(
        byte packetPayloadType,
        ReadOnlySpan<byte> payload,
        uint timestamp,
        uint timestampUnits,
        bool marker,
        int clockRate,
        RtpAudioLevel audioLevel)
    {
        if (payload.Length > sender.MaxPayloadSize)
        {
            return RtpAudioOutboundStatus.DestinationTooSmall;
        }

        if (staging.Length < payload.Length)
        {
            staging = new byte[Math.Max(payload.Length, 1500)];
        }

        payload.CopyTo(staging);
        try
        {
            // The sender copies the payload before it returns. A suppressed packet (no direction, inactive, no keys yet) counts as written: the media
            // timeline moves on while nobody can be sent to.
            _ = sender.Send(0, new RtpOutgoingPayload
            {
                Payload = staging.AsMemory(0, payload.Length),
                Timestamp = timestamp,
                Marker = marker,
                PayloadType = packetPayloadType,
                Extensions = new RtpExtensionValues { AudioLevel = audioLevel }
            });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return RtpAudioOutboundStatus.SenderRefused;
        }
        catch (ArgumentException)
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        nextTimestamp = timestamp + timestampUnits;
        lastTimestamp = timestamp;
        if (clockRate > 0)
        {
            lastClockRate = clockRate;
        }

        return RtpAudioOutboundStatus.Success;
    }

    private void Measure(in AudioFrameView frame) =>
        measuredLevel = MeasuresAudioLevel ? RtpAudioLevelMeter.Measure(frame) : RtpAudioLevel.None;

    private static int ClockRateOf(in RtpAudioFormatBinding binding) =>
        binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;

    private static bool FormatsMatch(in EncodedAudioFormat actual, in EncodedAudioFormat expected)
    {
        return actual.Encoding == expected.Encoding &&
            actual.SampleRate == expected.SampleRate &&
            actual.ChannelCount == expected.ChannelCount &&
            (actual.RtpClockRate ?? actual.SampleRate) == (expected.RtpClockRate ?? expected.SampleRate);
    }

    private static bool FormatsMatch(in AudioFormat actual, in AudioFormat expected)
    {
        return actual.SampleFormat == expected.SampleFormat &&
            actual.SampleRate == expected.SampleRate &&
            actual.ChannelCount == expected.ChannelCount;
    }

    private static bool TryConvertDurationToTimestampUnits(
        TimeSpan duration,
        in EncodedAudioFormat format,
        out uint timestampUnits)
    {
        timestampUnits = 0;
        int clockRate = format.RtpClockRate ?? format.SampleRate;
        if (duration <= TimeSpan.Zero || clockRate <= 0)
        {
            return false;
        }

        double units = duration.TotalSeconds * clockRate;
        if (units < 0.5 || units > uint.MaxValue)
        {
            return false;
        }

        timestampUnits = (uint)Math.Round(units);
        return timestampUnits != 0;
    }

    private sealed class EncodedSink(RtpAudioOutboundPump pump) : IEncodedAudioFrameViewSink
    {
        private RtpAudioFormatBinding binding;

        public RtpAudioOutboundStatus Status { get; private set; }

        public void Reset(in RtpAudioFormatBinding binding)
        {
            this.binding = binding;
            Status = RtpAudioOutboundStatus.Success;
        }

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            if (Status != RtpAudioOutboundStatus.Success)
            {
                return false;
            }

            Status = pump.WriteEncodedFrame(frame, binding);
            return Status == RtpAudioOutboundStatus.Success;
        }
    }
}
