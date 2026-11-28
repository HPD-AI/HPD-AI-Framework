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
    SinkBackpressure = 7
}

/// <summary>
/// Receives protected RTP-family packets without requiring per-packet allocation.
/// </summary>
public interface IProtectedRtpPacketSink
{
    /// <summary>Attempts to accept one protected packet.</summary>
    bool TryWrite(ReadOnlySpan<byte> packet);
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
    private readonly IPacketProtector rtpProtector;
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

    /// <summary>Gets the sender statistics, or false before the first packet was sent.</summary>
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
    internal RtpAudioOutboundStatus WritePayload(
        ReadOnlySpan<byte> payload,
        uint durationUnits,
        bool marker,
        uint timestampJump,
        Span<byte> packetScratch)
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
        return WritePacket(payload, nextSequenceNumber, timestamp, durationUnits, marker, packetScratch, binding);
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
        return WritePacket(frame.Data, sequenceNumber, timestamp, timestampUnits, marker: false, packetScratch.Span, binding);
    }

    private RtpAudioOutboundStatus WritePacket(
        ReadOnlySpan<byte> payload,
        ushort sequenceNumber,
        uint timestamp,
        uint timestampUnits,
        bool marker,
        Span<byte> packetScratch,
        in RtpAudioFormatBinding binding)
    {
        var header = new RtpHeader
        {
            PayloadType = payloadType,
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

        if (protectStatus != PacketProtectionStatus.Success)
        {
            return RtpAudioOutboundStatus.PacketProtectionFailed;
        }

        if (!sink.TryWrite(packetScratch[..protectedLength]))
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
        lastClockRate = binding.EncodedFormat.RtpClockRate ?? binding.EncodedFormat.SampleRate;
        return RtpAudioOutboundStatus.Success;
    }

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
