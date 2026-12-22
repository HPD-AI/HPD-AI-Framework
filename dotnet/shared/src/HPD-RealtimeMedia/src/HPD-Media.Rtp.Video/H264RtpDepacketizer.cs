#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Reads H.264 RTP payloads of packetization mode 0 or 1 (RFC 6184).
/// </summary>
/// <remarks>
/// Rejected: type 0; the types of the interleaved mode (25 to 27 and 29); types 30 and 31; a STAP-A that its lengths do not
/// fill exactly, has a zero length, or holds anything but types 1 to 23; an FU-A shorter than two bytes, with both S and E
/// set, or of anything but types 1 to 23; and, in mode 0, any STAP-A or FU-A. Types 1 to 23 pass, those no decoder knows
/// included.
/// </remarks>
public sealed class H264RtpDepacketizer : IRtpVideoDepacketizer
{
    private readonly H264PacketizationMode mode;

    /// <summary>Initializes a depacketiser of the negotiated packetization mode.</summary>
    public H264RtpDepacketizer(H264PacketizationMode mode)
    {
        if (mode is not (H264PacketizationMode.SingleNal or H264PacketizationMode.NonInterleaved))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only packetization modes 0 and 1 are supported.");
        }

        this.mode = mode;
    }

    /// <inheritdoc />
    public bool TryParse(ReadOnlySpan<byte> payload, bool marker, out RtpVideoPacketInfo info)
    {
        info = default;
        if (payload.IsEmpty)
        {
            return false;
        }

        var facts = default(Facts);
        var type = (H264NalUnitType)(payload[0] & 0x1F);
        bool nonInterleaved = mode == H264PacketizationMode.NonInterleaved;
        if (IsNalUnit(type))
        {
            facts.Add(type, payload.Length + H264RtpNalUnit.StartCode.Length);
            facts.ReadSps(type, payload);
            facts.FrameStart = CanStartAccessUnit(type, payload[1..]);
        }
        else if (type == H264NalUnitType.StapA && nonInterleaved)
        {
            int at = 1;
            do
            {
                if (payload.Length - at < 2)
                {
                    return false;
                }

                int length = (payload[at] << 8) | payload[at + 1];
                at += 2;
                if (length == 0 || length > payload.Length - at)
                {
                    return false;
                }

                ReadOnlySpan<byte> unit = payload.Slice(at, length);
                var unitType = (H264NalUnitType)(unit[0] & 0x1F);
                if (!IsNalUnit(unitType))
                {
                    return false;
                }

                if (facts.Count == 0)
                {
                    facts.FrameStart = CanStartAccessUnit(unitType, unit[1..]);
                }

                facts.Add(unitType, length + H264RtpNalUnit.StartCode.Length);
                facts.ReadSps(unitType, unit);
                at += length;
            }
            while (at < payload.Length);
        }
        else if (type == H264NalUnitType.FuA && nonInterleaved)
        {
            if (payload.Length < 2)
            {
                return false;
            }

            bool start = (payload[1] & 0x80) != 0;
            bool end = (payload[1] & 0x40) != 0;
            var unitType = (H264NalUnitType)(payload[1] & 0x1F);
            if ((start && end) || !IsNalUnit(unitType))
            {
                return false;
            }

            ReadOnlySpan<byte> fragment = payload[2..];
            facts.Add(unitType, fragment.Length + (start ? H264RtpNalUnit.StartCode.Length + 1 : 0));
            facts.Fragment = true;
            facts.FuStart = start;
            facts.FuEnd = end;
            facts.FrameStart = start && CanStartAccessUnit(unitType, fragment);
        }
        else
        {
            return false;
        }

        info = new RtpVideoPacketInfo(payload, 0, VideoEncoding.H264, facts.Length)
        {
            Marker = marker,
            FrameStartCandidate = facts.FrameStart,
            Width = facts.Width,
            Height = facts.Height,
            IsFragment = facts.Fragment,
            FuStart = facts.FuStart,
            FuEnd = facts.FuEnd,
            HasSps = facts.HasSps,
            HasPps = facts.HasPps,
            HasIdr = facts.HasIdr,
            NalUnitCount = facts.Count,
        };
        return true;
    }

    private static bool IsNalUnit(H264NalUnitType type) => (int)type is >= 1 and <= 23;

    // ITU-T H.264 section 7.4.1.2.3. A slice header begins with first_mb_in_slice, whose value 0 is a single 1 bit.
    private static bool CanStartAccessUnit(H264NalUnitType type, ReadOnlySpan<byte> body) => (int)type switch
    {
        1 or 2 or 5 => body.IsEmpty || (body[0] & 0x80) != 0,
        >= 6 and <= 9 => true,
        >= 13 and <= 18 => true,
        _ => false,
    };

    private struct Facts
    {
        public int Count;
        public int Length;
        public int Width;
        public int Height;
        public bool FrameStart;
        public bool Fragment;
        public bool FuStart;
        public bool FuEnd;
        public bool HasSps;
        public bool HasPps;
        public bool HasIdr;

        public void Add(H264NalUnitType type, int length)
        {
            Count++;
            Length += length;
            HasSps |= type == H264NalUnitType.Sps;
            HasPps |= type == H264NalUnitType.Pps;
            HasIdr |= type == H264NalUnitType.Idr;
        }

        // The size of the packet's first sequence parameter set that can be read.
        public void ReadSps(H264NalUnitType type, ReadOnlySpan<byte> unit)
        {
            if (type == H264NalUnitType.Sps && Width == 0 && H264Sps.TryParse(unit, out H264Sps sps))
            {
                Width = sps.Width;
                Height = sps.Height;
            }
        }
    }
}
