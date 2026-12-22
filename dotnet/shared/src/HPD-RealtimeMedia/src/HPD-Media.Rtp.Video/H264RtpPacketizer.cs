#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Splits H.264 access units into RTP payloads (RFC 6184). In mode 0 each NAL unit is one packet. In mode 1 units that fit
/// together are aggregated (STAP-A) and a unit that does not fit is fragmented (FU-A).
/// </summary>
public sealed class H264RtpPacketizer : IRtpVideoPacketizer
{
    private const int FuHeaderLength = 2;
    private const int StapHeaderLength = 1;
    private const int StapLengthSize = 2;

    private readonly H264PacketizationMode mode;

    // Both grow to what the stream's frames need and are used again.
    private Range[] units = new Range[8];
    private Group[] groups = new Group[8];
    private ReadOnlyMemory<byte> data;
    private RtpVideoPayloadLimits limits;
    private PayloadSplitter fragments;
    private int fragmentOffset;
    private int unitCount;
    private int groupCount;
    private int group;

    /// <summary>Initializes a stream of the negotiated packetization mode.</summary>
    public H264RtpPacketizer(H264PacketizationMode mode)
    {
        if (mode is not (H264PacketizationMode.SingleNal or H264PacketizationMode.NonInterleaved))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only packetization modes 0 and 1 are supported.");
        }

        this.mode = mode;
    }

    /// <inheritdoc />
    public VideoCodecStatus Begin(in EncodedVideoFrame frame, in RtpVideoPayloadLimits limits)
    {
        Clear();
        if (frame.Format.Encoding != VideoEncoding.H264)
        {
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (!FindUnits(frame.Data.Span))
        {
            return VideoCodecStatus.InvalidInput;
        }

        if (!limits.IsValid)
        {
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        this.limits = limits;
        VideoCodecStatus status = Plan();
        if (status != VideoCodecStatus.Success)
        {
            Clear();
            return status;
        }

        data = frame.Data;
        return VideoCodecStatus.Success;
    }

    /// <inheritdoc />
    public bool TryNext(Span<byte> payload, out int length, out bool marker)
    {
        length = 0;
        marker = false;
        if (group == groupCount)
        {
            return false;
        }

        Group current = groups[group];
        ReadOnlySpan<byte> frame = data.Span;
        if (current.Fragmented)
        {
            length = WriteFragment(frame[units[current.First]], current.First, payload);
        }
        else if (current.Count == 1)
        {
            ReadOnlySpan<byte> unit = frame[units[current.First]];
            EnsureRoom(payload, unit.Length);
            unit.CopyTo(payload);
            length = unit.Length;
            group++;
        }
        else
        {
            length = WriteAggregate(frame, current, payload);
            group++;
        }

        marker = group == groupCount;
        if (marker)
        {
            data = default;
        }

        return true;
    }

    private static void EnsureRoom(Span<byte> payload, int length)
    {
        if (payload.Length < length)
        {
            throw new ArgumentException("The destination is shorter than the next payload.", nameof(payload));
        }
    }

    private void Clear()
    {
        data = default;
        fragments = default;
        fragmentOffset = 0;
        unitCount = 0;
        groupCount = 0;
        group = 0;
    }

    // The units of the access unit. Types 0 and 24 to 31 would read as something else at the receiver.
    private bool FindUnits(ReadOnlySpan<byte> accessUnit)
    {
        H264AnnexBEnumerator enumerator = H264Nal.EnumerateAnnexB(accessUnit);
        while (enumerator.MoveNext())
        {
            int type = enumerator.Current[0] & 0x1F;
            if (type is 0 or >= 24)
            {
                return false;
            }

            if (unitCount == units.Length)
            {
                Array.Resize(ref units, unitCount * 2);
            }

            units[unitCount++] = enumerator.CurrentOffset..(enumerator.CurrentOffset + enumerator.Current.Length);
        }

        return unitCount > 0;
    }

    private int UnitLength(int index) => units[index].End.Value - units[index].Start.Value;

    // The room of a packet that begins with the access unit's unit `first` and ends with its unit `last`.
    private int Room(int first, int last)
    {
        bool isFirst = first == 0;
        bool isLast = last == unitCount - 1;
        int reduction = isFirst && isLast ? limits.SinglePacketReduction
            : isFirst ? limits.FirstPacketReduction
            : isLast ? limits.LastPacketReduction
            : 0;
        return limits.MaxPayloadLength - reduction;
    }

    private bool TrySplit(int unit, out PayloadSplitter splitter) =>
        PayloadSplitter.TryCreate(
            UnitLength(unit) - 1,
            limits.MaxPayloadLength - FuHeaderLength,
            unit == 0 ? limits.FirstPacketReduction : 0,
            unit == unitCount - 1 ? limits.LastPacketReduction : 0,
            single: 0,
            minFirst: 1,
            allowSingle: false,
            out splitter);

    // Decides every packet before the first is written, so that a frame is never given up partway.
    private VideoCodecStatus Plan()
    {
        int first = 0;
        while (first < unitCount)
        {
            int count = mode == H264PacketizationMode.NonInterleaved ? AggregateCount(first) : 1;
            bool fragmented = false;
            if (count == 1 && UnitLength(first) > Room(first, first))
            {
                if (mode == H264PacketizationMode.SingleNal)
                {
                    return VideoCodecStatus.InvalidInput;
                }

                if (!TrySplit(first, out _))
                {
                    return VideoCodecStatus.UnsupportedConfiguration;
                }

                fragmented = true;
            }

            if (groupCount == groups.Length)
            {
                Array.Resize(ref groups, groupCount * 2);
            }

            groups[groupCount++] = new Group(first, count, fragmented);
            first += count;
        }

        return VideoCodecStatus.Success;
    }

    // How many units from `first` go into one STAP-A; 1 when none can be aggregated with it.
    private int AggregateCount(int first)
    {
        int count = 1;
        long size = StapHeaderLength;
        for (int last = first; last < unitCount; last++)
        {
            if (UnitLength(last) > ushort.MaxValue)
            {
                break;
            }

            size += StapLengthSize + UnitLength(last);
            if (size <= Room(first, last))
            {
                count = last - first + 1;
            }
            else if (size > limits.MaxPayloadLength)
            {
                // A later unit cannot fit either; short of this, the last unit's reduction may still differ.
                break;
            }
        }

        return count;
    }

    private int WriteAggregate(ReadOnlySpan<byte> frame, Group current, Span<byte> payload)
    {
        int length = StapHeaderLength;
        for (int i = current.First; i < current.First + current.Count; i++)
        {
            length += StapLengthSize + UnitLength(i);
        }

        EnsureRoom(payload, length);
        int forbidden = 0;
        int referenceIdc = 0;
        int at = StapHeaderLength;
        for (int i = current.First; i < current.First + current.Count; i++)
        {
            ReadOnlySpan<byte> unit = frame[units[i]];
            forbidden |= unit[0] & 0x80;
            referenceIdc = Math.Max(referenceIdc, unit[0] & 0x60);
            payload[at] = (byte)(unit.Length >> 8);
            payload[at + 1] = (byte)unit.Length;
            unit.CopyTo(payload[(at + StapLengthSize)..]);
            at += StapLengthSize + unit.Length;
        }

        payload[0] = (byte)(forbidden | referenceIdc | (int)H264NalUnitType.StapA);
        return length;
    }

    private int WriteFragment(ReadOnlySpan<byte> unit, int index, Span<byte> payload)
    {
        if (!fragments.HasNext)
        {
            TrySplit(index, out fragments);
            fragmentOffset = 1;
        }

        int chunk = fragments.Peek();
        EnsureRoom(payload, FuHeaderLength + chunk);
        bool start = fragmentOffset == 1;
        fragments.Next();
        bool end = !fragments.HasNext;
        payload[0] = (byte)((unit[0] & 0xE0) | (int)H264NalUnitType.FuA);
        payload[1] = (byte)((start ? 0x80 : 0) | (end ? 0x40 : 0) | (unit[0] & 0x1F));
        unit.Slice(fragmentOffset, chunk).CopyTo(payload[FuHeaderLength..]);
        fragmentOffset += chunk;
        if (end)
        {
            group++;
        }

        return FuHeaderLength + chunk;
    }

    private readonly record struct Group(int First, int Count, bool Fragmented);
}
