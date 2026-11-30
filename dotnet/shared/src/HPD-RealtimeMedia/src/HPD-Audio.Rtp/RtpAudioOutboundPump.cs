#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

/// <summary>
/// Classifies RTP audio outbound processing results without exceptions for packet flow.
/// </summary>
public enum RtpAudioOutboundStatus
{
    /// <summary>The frame was accepted and any produced packets were written.</summary>
    Success = 0,

    /// <summary>The RTP payload map changed and the caller must create a new pump or packet boundary.</summary>
    FormatMapChanged = 1,

    /// <summary>The configured encoder output does not match the payload type binding.</summary>
    UnsupportedFormat = 2,

    /// <summary>The source frame was invalid for the configured encoder.</summary>
    InvalidFrame = 3,

    /// <summary>The configured encoder rejected the frame.</summary>
    EncodeFailed = 4,

    /// <summary>The caller-provided packet scratch buffer was too small.</summary>
    DestinationTooSmall = 5,

    /// <summary>The packet protector rejected the RTP packet.</summary>
    PacketProtectionFailed = 6,

    /// <summary>The protected packet sink could not accept output.</summary>
    SinkBackpressure = 7,

    /// <summary>The SRTP master key reached its lifetime; the packet was not sent and new keys are needed.</summary>
    KeyExpired = 8
}

/// <summary>
/// Receives protected RTP-family packets without requiring per-packet allocation.
/// </summary>
public interface IProtectedRtpPacketSink
{
    /// <summary>Attempts to accept one protected packet.</summary>
    bool TryWrite(ReadOnlySpan<byte> packet);

    /// <summary>
    /// Attempts to accept one protected packet with the RFC 6464 audio level of its audio, measured before encoding, or
    /// <see cref="RtpAudioLevel.None"/> for a packet without audio. A sink that does not use levels ignores it.
    /// </summary>
    bool TryWrite(ReadOnlySpan<byte> packet, RtpAudioLevel audioLevel) => TryWrite(packet);
}

/// <summary>
/// What an RTCP Sender Report needs from the sending side (RFC 3550 section 6.4.1).
/// </summary>
public readonly struct RtpSenderStatistics
{
    /// <summary>Gets the local SSRC.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the number of RTP packets sent, wrapping at 2^32.</summary>
    public required uint PacketCount { get; init; }

    /// <summary>Gets the number of payload octets sent (headers and SRTP tags excluded), wrapping at 2^32.</summary>
    public required uint OctetCount { get; init; }

    /// <summary>Gets the RTP timestamp of the last packet sent.</summary>
    public required uint LastRtpTimestamp { get; init; }

    /// <summary>Gets the RTP clock rate of the last packet sent.</summary>
    public required int ClockRate { get; init; }
}

/// <summary>
/// Moves one outbound PCM frame through realtime encode, RTP write, in-place SRTP protect, and protected packet output.
/// </summary>
public sealed class RtpAudioOutboundPump
{
    private readonly IRealtimeAudioEncoder encoder;
    private IRtpAudioFormatMap formatMap;
    private IPacketProtector rtpProtector;
    private readonly IProtectedRtpPacketSink sink;
    private readonly uint ssrc;
    private readonly byte payloadType;
    private readonly EncodedSink encodedSink;
    private ulong formatMapVersion;
    private ushort nextSequenceNumber;
    private uint nextTimestamp;
    private uint packetCount;
    private uint octetCount;
    private uint lastTimestamp;
    private int lastClockRate;
    private bool markNext;
    private RtpAudioLevel measuredLevel;

    /// <summary>
    /// Initializes a new instance of the <see cref="RtpAudioOutboundPump"/> class.
    /// </summary>
    public RtpAudioOutboundPump(
        IRealtimeAudioEncoder encoder,
        IRtpAudioFormatMap formatMap,
        IPacketProtector rtpProtector,
        IProtectedRtpPacketSink sink,
        uint ssrc,
        byte payloadType,
        ushort initialSequenceNumber = 0,
        uint initialTimestamp = 0)
    {
        this.encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
        this.rtpProtector = rtpProtector ?? throw new ArgumentNullException(nameof(rtpProtector));
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        this.ssrc = ssrc;
        this.payloadType = payloadType;
        nextSequenceNumber = initialSequenceNumber;
        nextTimestamp = initialTimestamp;
        formatMapVersion = formatMap.Version;
        encodedSink = new EncodedSink(this);
    }

    /// <summary>Gets the local SSRC.</summary>
    public uint Ssrc => ssrc;

    /// <summary>
    /// Gets the sender statistics, or false before the first packet was sent. Packet and octet counts include
    /// telephone-event and comfort-noise packets; the last RTP timestamp follows the audio timeline.
    /// </summary>
    public bool TryGetSenderStatistics(out RtpSenderStatistics statistics)
    {
        statistics = new RtpSenderStatistics
        {
            Ssrc = ssrc,
            PacketCount = packetCount,
            OctetCount = octetCount,
            LastRtpTimestamp = lastTimestamp,
            ClockRate = lastClockRate
        };
        return lastClockRate > 0;
    }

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
    /// Gets or sets whether each frame's RFC 6464 audio level is measured before it is encoded, and handed to the sink with
    /// the packets of that frame. Off by default; a session sets it when its path carries the level.
    /// </summary>
    internal bool MeasuresAudioLevel { get; set; }

    /// <summary>Gets the level of the frame encoded last, or <see cref="RtpAudioLevel.None"/> when levels are not measured.</summary>
    internal RtpAudioLevel MeasuredLevel => measuredLevel;

    /// <summary>Gets the maximum bytes the protector adds to a packet (authentication tag, index, MKI).</summary>
    internal int ProtectionOverhead => rtpProtector.MaximumExpansionBytes;

    /// <summary>
    /// Sets the marker bit on the next audio packet <see cref="ProcessFrame"/> writes: the first packet of a
    /// talkspurt (RFC 3551 section 4.1).
    /// </summary>
    internal void MarkNextPacket() => markNext = true;

    /// <summary>
    /// Switches to a new outbound protector (new SRTP keys after a rekey) from the next packet on. SSRC,
    /// sequence numbers, and timestamps carry on; the new protector starts its own rollover counter.
    /// </summary>
    internal void UpdateProtector(IPacketProtector protector) =>
        rtpProtector = protector ?? throw new ArgumentNullException(nameof(protector));

    /// <summary>
    /// Switches to a renegotiated payload map. SSRC, sequence numbers, timestamps, and the SRTP
    /// protector (with its rollover counter) carry on, so the receiver sees one continuous stream.
    /// </summary>
    public void UpdateFormatMap(IRtpAudioFormatMap formatMap)
    {
        this.formatMap = formatMap ?? throw new ArgumentNullException(nameof(formatMap));
        formatMapVersion = formatMap.Version;
    }

    /// <summary>
    /// Encodes and protects one outbound PCM frame using caller-provided packet scratch storage.
    /// </summary>
    public RtpAudioOutboundStatus ProcessFrame(in AudioFrameView frame, Memory<byte> packetScratch)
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
        encodedSink.Reset(packetScratch, binding);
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
    /// <param name="packetScratch">Where the packet is built and protected.</param>
    /// <param name="audioLevel">The audio level of the PCM the unit was encoded from, or <see cref="RtpAudioLevel.None"/>.</param>
    internal RtpAudioOutboundStatus WritePayload(
        ReadOnlySpan<byte> payload,
        uint durationUnits,
        bool marker,
        uint timestampJump,
        Span<byte> packetScratch,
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
        return WritePacket(payloadType, payload, nextSequenceNumber, timestamp, durationUnits, marker, packetScratch, ClockRateOf(binding), audioLevel);
    }

    /// <summary>
    /// Packetizes, protects, and writes one auxiliary packet of the audio stream, such as an RFC 4733 telephone event
    /// or an RFC 3389 comfort-noise packet: the same SSRC, the next sequence number, and the same protector, but its own
    /// payload type and timestamp. The audio timeline (<see cref="NextTimestamp"/>) does not move.
    /// </summary>
    /// <param name="payloadType">The payload type, 0-127.</param>
    /// <param name="payload">The payload.</param>
    /// <param name="timestamp">The packet's RTP timestamp, such as the event's start.</param>
    /// <param name="marker">The RTP marker bit: set on the first packet of an event (RFC 4733 section 2.5.1.2).</param>
    /// <param name="packetScratch">Where the packet is built and protected.</param>
    /// <param name="timelineTimestamp">
    /// The audio timeline position of the packet's slot. Sender Reports extrapolate from it rather than from an event
    /// packet's start timestamp, which stays fixed while the event lasts.
    /// </param>
    internal RtpAudioOutboundStatus WriteEventPacket(
        byte payloadType,
        ReadOnlySpan<byte> payload,
        uint timestamp,
        bool marker,
        Span<byte> packetScratch,
        uint timelineTimestamp)
    {
        if (payloadType > 127)
        {
            return RtpAudioOutboundStatus.UnsupportedFormat;
        }

        uint next = nextTimestamp;
        RtpAudioOutboundStatus status = WritePacket(payloadType, payload, nextSequenceNumber, timestamp, 0, marker, packetScratch, ClockRate, RtpAudioLevel.None);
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

    private RtpAudioOutboundStatus WriteEncodedFrame(in EncodedAudioFrameView frame, Memory<byte> packetScratch, in RtpAudioFormatBinding binding)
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

        ushort sequenceNumber = frame.RtpSequenceNumber ?? nextSequenceNumber;
        uint timestamp = frame.RtpTimestamp ?? nextTimestamp;
        bool marker = markNext;
        RtpAudioOutboundStatus status = WritePacket(payloadType, frame.Data, sequenceNumber, timestamp, timestampUnits, marker, packetScratch.Span, ClockRateOf(binding), measuredLevel);
        if (status == RtpAudioOutboundStatus.Success)
        {
            markNext = false;
        }

        return status;
    }

    private RtpAudioOutboundStatus WritePacket(
        byte packetPayloadType,
        ReadOnlySpan<byte> payload,
        ushort sequenceNumber,
        uint timestamp,
        uint timestampUnits,
        bool marker,
        Span<byte> packetScratch,
        int clockRate,
        RtpAudioLevel audioLevel)
    {
        var header = new RtpHeader
        {
            PayloadType = packetPayloadType,
            SequenceNumber = sequenceNumber,
            Timestamp = timestamp,
            Ssrc = ssrc,
            Marker = marker
        };

        RtpPacketStatus writeStatus = RtpPacketWriter.TryWrite(
            header,
            ReadOnlySpan<uint>.Empty,
            payload,
            ReadOnlySpan<byte>.Empty,
            packetScratch,
            out int rtpLength);
        if (writeStatus == RtpPacketStatus.DestinationTooSmall)
        {
            return RtpAudioOutboundStatus.DestinationTooSmall;
        }

        if (writeStatus != RtpPacketStatus.Success)
        {
            return RtpAudioOutboundStatus.InvalidFrame;
        }

        PacketProtectionStatus protectStatus = rtpProtector.Protect(packetScratch, rtpLength, out int protectedLength);
        if (protectStatus == PacketProtectionStatus.DestinationTooSmall)
        {
            return RtpAudioOutboundStatus.DestinationTooSmall;
        }

        if (protectStatus == PacketProtectionStatus.KeyExpired)
        {
            return RtpAudioOutboundStatus.KeyExpired;
        }

        if (protectStatus != PacketProtectionStatus.Success)
        {
            return RtpAudioOutboundStatus.PacketProtectionFailed;
        }

        if (!sink.TryWrite(packetScratch[..protectedLength], audioLevel))
        {
            return RtpAudioOutboundStatus.SinkBackpressure;
        }

        nextSequenceNumber = (ushort)(sequenceNumber + 1);
        nextTimestamp = timestamp + timestampUnits;
        unchecked
        {
            packetCount++;
            octetCount += (uint)payload.Length;
        }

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
        private Memory<byte> packetScratch;
        private RtpAudioFormatBinding binding;

        public RtpAudioOutboundStatus Status { get; private set; }

        public void Reset(Memory<byte> packetScratch, in RtpAudioFormatBinding binding)
        {
            this.packetScratch = packetScratch;
            this.binding = binding;
            Status = RtpAudioOutboundStatus.Success;
        }

        public bool TryWrite(in EncodedAudioFrameView frame)
        {
            if (Status != RtpAudioOutboundStatus.Success)
            {
                return false;
            }

            Status = pump.WriteEncodedFrame(frame, packetScratch, binding);
            return Status == RtpAudioOutboundStatus.Success;
        }
    }
}
