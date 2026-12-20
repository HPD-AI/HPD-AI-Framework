#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Feedback;

/// <summary>
/// One 16-bit packet metric block of an RTP congestion control feedback report (RFC 8888 section 3.1): the R bit, the two ECN
/// bits and the 13-bit arrival time offset.
/// </summary>
public readonly struct RtcpCongestionControlMetric : IEquatable<RtcpCongestionControlMetric>
{
    /// <summary>The arrival time offset that reports an over-range measurement: the packet arrived more than 8189/1024 s before the report timestamp.</summary>
    public const ushort OverRangeOffset = 0x1FFE;

    /// <summary>The arrival time offset that reports an unavailable measurement, or an arrival after the report timestamp.</summary>
    public const ushort UnavailableOffset = 0x1FFF;

    private readonly ushort wire;

    private RtcpCongestionControlMetric(ushort wire) => this.wire = wire;

    /// <summary>Gets the metric of a packet that was not (yet) received: all 16 bits zero (RFC 8888 section 3.1: the ECN and ATO bits are zero and ignored).</summary>
    public static RtcpCongestionControlMetric NotReceived => default;

    /// <summary>Gets the 16 bits as they appear on the wire.</summary>
    public ushort Wire => wire;

    /// <summary>Gets a value indicating whether the packet was received (the R bit).</summary>
    public bool Received => (wire & 0x8000) != 0;

    /// <summary>Gets the echoed ECN mark of a received packet: 0 not-ECT, 1 ECT(1), 2 ECT(0), 3 CE (RFC 3168 section 5); 0 for a packet not received.</summary>
    public int Ecn => Received ? (wire >> 13) & 0x3 : 0;

    /// <summary>Gets the 13-bit arrival time offset of a received packet, in 1/1024 s before the report timestamp; 0 for a packet not received.</summary>
    public int ArrivalTimeOffset => Received ? wire & 0x1FFF : 0;

    /// <summary>Gets a value indicating whether the packet was received and its offset is the over-range value.</summary>
    public bool IsOverRange => Received && ArrivalTimeOffset == OverRangeOffset;

    /// <summary>Gets a value indicating whether the packet was received and its offset is the unavailable value.</summary>
    public bool IsUnavailable => Received && ArrivalTimeOffset == UnavailableOffset;

    /// <summary>Creates the metric of a received packet.</summary>
    /// <param name="arrivalTimeOffset">The 13-bit offset in 1/1024 s, including the two reserved values.</param>
    /// <param name="ecn">The ECN mark, 0 to 3.</param>
    public static RtcpCongestionControlMetric ReceivedPacket(int arrivalTimeOffset, int ecn = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(arrivalTimeOffset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(arrivalTimeOffset, 0x1FFF);
        ArgumentOutOfRangeException.ThrowIfNegative(ecn);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ecn, 3);
        return new RtcpCongestionControlMetric((ushort)(0x8000 | (ecn << 13) | arrivalTimeOffset));
    }

    /// <summary>Reads a metric from its wire form.</summary>
    /// <param name="wire">The 16 bits.</param>
    public static RtcpCongestionControlMetric FromWire(ushort wire) => new(wire);

    /// <inheritdoc/>
    public bool Equals(RtcpCongestionControlMetric other) => wire == other.wire;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RtcpCongestionControlMetric other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => wire;

    /// <summary>Compares two metrics by their wire form.</summary>
    public static bool operator ==(RtcpCongestionControlMetric left, RtcpCongestionControlMetric right) => left.Equals(right);

    /// <summary>Compares two metrics by their wire form.</summary>
    public static bool operator !=(RtcpCongestionControlMetric left, RtcpCongestionControlMetric right) => !left.Equals(right);
}

/// <summary>One report block of an RTP congestion control feedback report: the packets of one SSRC from <see cref="BeginSequence"/> on.</summary>
public readonly ref struct RtcpCongestionControlBlockView
{
    private readonly ReadOnlySpan<byte> metrics;

    internal RtcpCongestionControlBlockView(uint ssrc, ushort beginSequence, int count, ReadOnlySpan<byte> metrics)
    {
        Ssrc = ssrc;
        BeginSequence = beginSequence;
        MetricCount = count;
        this.metrics = metrics;
    }

    /// <summary>Gets the SSRC of the RTP stream the block reports on.</summary>
    public uint Ssrc { get; }

    /// <summary>Gets the RTP sequence number of the first packet metric block (<c>begin_seq</c>).</summary>
    public ushort BeginSequence { get; }

    /// <summary>Gets the number of packet metric blocks (<c>num_reports</c>), 0 to 16384. The metric at index <c>i</c> is the packet numbered <c>BeginSequence + i</c> modulo 65536.</summary>
    public int MetricCount { get; }

    /// <summary>Gets the metric at <paramref name="index"/>.</summary>
    public RtcpCongestionControlMetric GetMetric(int index)
    {
        if ((uint)index >= (uint)MetricCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return RtcpCongestionControlMetric.FromWire(BinaryPrimitives.ReadUInt16BigEndian(metrics.Slice(index * 2, 2)));
    }
}

/// <summary>Iterates the report blocks of a parsed congestion control feedback report.</summary>
public ref struct RtcpCongestionControlBlockEnumerator
{
    private ReadOnlySpan<byte> remaining;

    internal RtcpCongestionControlBlockEnumerator(ReadOnlySpan<byte> blocks)
    {
        remaining = blocks;
        Current = default;
    }

    /// <summary>Gets the current block.</summary>
    public RtcpCongestionControlBlockView Current { get; private set; }

    /// <summary>Advances to the next block.</summary>
    public bool MoveNext()
    {
        if (remaining.IsEmpty)
        {
            Current = default;
            return false;
        }

        // The parse validated every block: they are well-formed and end at the report timestamp.
        int count = BinaryPrimitives.ReadUInt16BigEndian(remaining.Slice(6, 2));
        Current = new RtcpCongestionControlBlockView(
            BinaryPrimitives.ReadUInt32BigEndian(remaining[..4]),
            BinaryPrimitives.ReadUInt16BigEndian(remaining.Slice(4, 2)),
            count,
            remaining.Slice(8, count * 2));
        remaining = remaining[(8 + RtcpCongestionControlFeedbackReader.PaddedMetricBytes(count))..];
        return true;
    }

    /// <summary>Returns this enumerator, so a <c>foreach</c> works on a view.</summary>
    public readonly RtcpCongestionControlBlockEnumerator GetEnumerator() => this;
}

/// <summary>A parsed RTP congestion control feedback report (RFC 8888 section 3.1) over the packet's bytes.</summary>
public readonly ref struct RtcpCongestionControlFeedbackView
{
    private readonly ReadOnlySpan<byte> blocks;

    internal RtcpCongestionControlFeedbackView(uint senderSsrc, uint reportTimestamp, int blockCount, ReadOnlySpan<byte> blocks)
    {
        SenderSsrc = senderSsrc;
        ReportTimestamp = reportTimestamp;
        BlockCount = blockCount;
        this.blocks = blocks;
    }

    /// <summary>Gets the SSRC of the RTCP packet sender.</summary>
    public uint SenderSsrc { get; }

    /// <summary>
    /// Gets the report timestamp (RTS): the middle 32 bits of an NTP timestamp, in 1/65536 s, from the clock that gives the NTP timestamp of
    /// sender reports. The arrival time offsets of the report are before it.
    /// </summary>
    public uint ReportTimestamp { get; }

    /// <summary>Gets the number of report blocks.</summary>
    public int BlockCount { get; }

    /// <summary>Gets an enumerator over the report blocks.</summary>
    public RtcpCongestionControlBlockEnumerator GetEnumerator() => new(blocks);
}

/// <summary>Parses RTP congestion control feedback (RFC 8888, RTCP packet type 205, FMT 11) without allocating.</summary>
public static class RtcpCongestionControlFeedbackReader
{
    /// <summary>The feedback message type of the report (RFC 8888 section 3.1).</summary>
    public const int FeedbackMessageType = 11;

    /// <summary>The most packet metric blocks one report block may carry (RFC 8888 section 3.1: one quarter of the sequence number space).</summary>
    public const int MaximumMetricsPerBlock = 16384;

    private const int HeaderLength = 8;
    private const int BlockHeaderLength = 8;
    private const int TimestampLength = 4;

    /// <summary>Gets the bytes a block of <paramref name="metricCount"/> metrics takes, with its 16-bit zero padding to a 32-bit boundary.</summary>
    internal static int PaddedMetricBytes(int metricCount) => ((metricCount * 2) + 3) & ~3;

    /// <summary>
    /// Attempts to parse a report. The structure is validated up front: the length field, every block, and the report timestamp
    /// that closes the packet, so the enumerator cannot fail.
    /// </summary>
    /// <param name="packet">The whole RTCP packet.</param>
    /// <param name="feedback">The report, viewing <paramref name="packet"/>.</param>
    /// <returns>
    /// <see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.UnsupportedPacketType"/> when it is not a type 205 FMT 11
    /// packet; <see cref="RtcpPacketStatus.InvalidPacket"/> when its structure is wrong, including a block of more than 16384 metrics.
    /// </returns>
    public static RtcpPacketStatus TryParse(ReadOnlySpan<byte> packet, out RtcpCongestionControlFeedbackView feedback)
    {
        feedback = default;
        if (packet.Length < HeaderLength + TimestampLength || (packet[0] >> 6) != 2)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.TransportFeedback || (packet[0] & 0x1F) != FeedbackMessageType)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        if ((packet[0] & 0x20) != 0 || (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)) + 1) * 4 != packet.Length)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        ReadOnlySpan<byte> blocks = packet[HeaderLength..^TimestampLength];
        int blockCount = 0;
        ReadOnlySpan<byte> scan = blocks;
        while (!scan.IsEmpty)
        {
            if (scan.Length < BlockHeaderLength)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            int count = BinaryPrimitives.ReadUInt16BigEndian(scan.Slice(6, 2));
            int length = BlockHeaderLength + PaddedMetricBytes(count);
            if (count > MaximumMetricsPerBlock || length > scan.Length)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            scan = scan[length..];
            blockCount++;
        }

        feedback = new RtcpCongestionControlFeedbackView(
            BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(packet[^TimestampLength..]),
            blockCount,
            blocks);
        return RtcpPacketStatus.Success;
    }
}

/// <summary>
/// Writes an RTP congestion control feedback report (RFC 8888 section 3.1) into caller-owned storage, one report block at a
/// time, so the caller splits a report that would not fit the path MTU (section 3.1).
/// </summary>
public ref struct RtcpCongestionControlFeedbackWriter
{
    private const int HeaderLength = 8;
    private const int BlockHeaderLength = 8;
    private const int TimestampLength = 4;

    private readonly Span<byte> destination;
    private int written;
    private int blocks;

    private RtcpCongestionControlFeedbackWriter(Span<byte> destination, uint senderSsrc)
    {
        this.destination = destination;
        destination[0] = (2 << 6) | RtcpCongestionControlFeedbackReader.FeedbackMessageType;
        destination[1] = (byte)RtcpPacketType.TransportFeedback;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), senderSsrc);
        written = HeaderLength;
        blocks = 0;
    }

    /// <summary>Gets the bytes the packet takes if <see cref="TryFinish"/> is called now.</summary>
    public readonly int Length => written + TimestampLength;

    /// <summary>Gets the number of report blocks written so far.</summary>
    public readonly int BlockCount => blocks;

    /// <summary>Starts a report.</summary>
    /// <param name="destination">Where the packet is written; at least 12 bytes.</param>
    /// <param name="senderSsrc">The SSRC of the RTCP packet sender.</param>
    /// <param name="writer">The writer.</param>
    /// <returns><see cref="RtcpPacketStatus.Success"/>, or <see cref="RtcpPacketStatus.DestinationTooSmall"/>.</returns>
    public static RtcpPacketStatus TryBegin(Span<byte> destination, uint senderSsrc, out RtcpCongestionControlFeedbackWriter writer)
    {
        if (destination.Length < HeaderLength + TimestampLength)
        {
            writer = default;
            return RtcpPacketStatus.DestinationTooSmall;
        }

        writer = new RtcpCongestionControlFeedbackWriter(destination, senderSsrc);
        return RtcpPacketStatus.Success;
    }

    /// <summary>
    /// Appends a report block: the packets numbered <paramref name="beginSequence"/> and up, one metric each. An odd count is
    /// followed by 16 bits of zero padding (section 3.1).
    /// </summary>
    /// <param name="ssrc">The SSRC of the RTP stream.</param>
    /// <param name="beginSequence">The RTP sequence number of the first metric.</param>
    /// <param name="metrics">The metrics, at most 16384; none is allowed.</param>
    /// <returns>
    /// <see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.InvalidPacket"/> for more than 16384 metrics;
    /// <see cref="RtcpPacketStatus.DestinationTooSmall"/> when the block and the report timestamp no longer fit, which leaves the report as it was.
    /// </returns>
    public RtcpPacketStatus TryAddBlock(uint ssrc, ushort beginSequence, scoped ReadOnlySpan<RtcpCongestionControlMetric> metrics)
    {
        if (metrics.Length > RtcpCongestionControlFeedbackReader.MaximumMetricsPerBlock)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int length = BlockHeaderLength + RtcpCongestionControlFeedbackReader.PaddedMetricBytes(metrics.Length);
        if (written + length + TimestampLength > destination.Length)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        Span<byte> block = destination.Slice(written, length);
        BinaryPrimitives.WriteUInt32BigEndian(block[..4], ssrc);
        BinaryPrimitives.WriteUInt16BigEndian(block.Slice(4, 2), beginSequence);
        BinaryPrimitives.WriteUInt16BigEndian(block.Slice(6, 2), (ushort)metrics.Length);
        for (int i = 0; i < metrics.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(block.Slice(BlockHeaderLength + (i * 2), 2), metrics[i].Wire);
        }

        if ((metrics.Length & 1) != 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(block.Slice(BlockHeaderLength + (metrics.Length * 2), 2), 0);
        }

        written += length;
        blocks++;
        return RtcpPacketStatus.Success;
    }

    /// <summary>Closes the report with its timestamp and writes the length field.</summary>
    /// <param name="reportTimestamp">The report timestamp (RTS): the middle 32 bits of the NTP time the report describes.</param>
    /// <param name="bytesWritten">The packet's length.</param>
    /// <returns><see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.InvalidPacket"/> when no block was added.</returns>
    public RtcpPacketStatus TryFinish(uint reportTimestamp, out int bytesWritten)
    {
        bytesWritten = 0;
        if (blocks == 0)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(written, TimestampLength), reportTimestamp);
        bytesWritten = written + TimestampLength;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), (ushort)((bytesWritten / 4) - 1));
        return RtcpPacketStatus.Success;
    }
}
