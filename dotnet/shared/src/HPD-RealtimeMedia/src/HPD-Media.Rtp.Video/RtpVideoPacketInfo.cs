#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// The facts of one RTP video packet. It refers to the parsed payload; to keep the facts, keep the payload and parse it again.
/// </summary>
public readonly ref struct RtpVideoPacketInfo
{
    private readonly ReadOnlySpan<byte> payload;
    private readonly int frameDataOffset;

    internal RtpVideoPacketInfo(ReadOnlySpan<byte> payload, int frameDataOffset, VideoEncoding encoding, int frameDataLength)
    {
        this.payload = payload;
        this.frameDataOffset = frameDataOffset;
        Encoding = encoding;
        FrameDataLength = frameDataLength;
    }

    /// <summary>Gets the encoding of the payload.</summary>
    public VideoEncoding Encoding { get; }

    /// <summary>
    /// Gets the RTP marker bit. A sender of VP8 sets it on the last packet of a frame; an H.264 receiver must not rely on it
    /// (RFC 6184 section 5.1).
    /// </summary>
    public bool Marker { get; init; }

    /// <summary>
    /// Gets a value indicating whether a frame may begin with this packet. For VP8 it is the start of the first partition. For
    /// H.264 the packet's first NAL unit is one that can lead an access unit (ITU-T H.264 section 7.4.1.2.3): SEI, a parameter
    /// set, an access unit delimiter, types 13 to 18, or a slice that starts at the first macroblock.
    /// </summary>
    public bool FrameStartCandidate { get; init; }

    /// <summary>
    /// Gets a value indicating whether this packet begins a VP8 keyframe. It is false for H.264, where <see cref="HasIdr"/>
    /// says that the packet holds a part of an IDR picture.
    /// </summary>
    public bool IsKeyFrameStart { get; init; }

    /// <summary>Gets the picture width the packet carries (a VP8 keyframe header or an H.264 SPS), or zero.</summary>
    public int Width { get; init; }

    /// <summary>Gets the picture height the packet carries, or zero.</summary>
    public int Height { get; init; }

    /// <summary>Gets the payload descriptor of a VP8 packet; null for H.264.</summary>
    public Vp8RtpDescriptor? Vp8 { get; init; }

    /// <summary>Gets a value indicating whether the packet is an H.264 fragment (FU-A).</summary>
    public bool IsFragment { get; init; }

    /// <summary>Gets a value indicating whether the packet is the first fragment of its NAL unit.</summary>
    public bool FuStart { get; init; }

    /// <summary>Gets a value indicating whether the packet is the last fragment of its NAL unit.</summary>
    public bool FuEnd { get; init; }

    /// <summary>Gets a value indicating whether the packet holds a sequence parameter set, or a fragment of one.</summary>
    public bool HasSps { get; init; }

    /// <summary>Gets a value indicating whether the packet holds a picture parameter set, or a fragment of one.</summary>
    public bool HasPps { get; init; }

    /// <summary>Gets a value indicating whether the packet holds an IDR slice, or a fragment of one.</summary>
    public bool HasIdr { get; init; }

    /// <summary>Gets the number of H.264 NAL units, or fragments of one, in the packet; zero for VP8.</summary>
    public int NalUnitCount { get; init; }

    /// <summary>Gets the number of bytes the packet adds to the encoded frame.</summary>
    public int FrameDataLength { get; }

    /// <summary>Enumerates the H.264 NAL units of the packet, in order; nothing for VP8.</summary>
    public H264RtpNalUnitEnumerator EnumerateNalUnits() =>
        Encoding == VideoEncoding.H264 ? new H264RtpNalUnitEnumerator(payload) : default;

    /// <summary>
    /// Writes what the packet adds to the encoded frame: the VP8 bytes after the descriptor, or the H.264 NAL units as an
    /// Annex B byte stream, a four-byte start code and the header before each unit that starts here. The frame is what the
    /// packets of it write, one after the other in sequence order.
    /// </summary>
    /// <param name="destination">Receives <see cref="FrameDataLength"/> bytes.</param>
    /// <param name="bytesWritten">The bytes written.</param>
    /// <returns>False, with nothing written, when <paramref name="destination"/> is too small.</returns>
    public bool TryWriteFrameData(Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.Length < FrameDataLength)
        {
            return false;
        }

        if (Encoding != VideoEncoding.H264)
        {
            payload[frameDataOffset..].CopyTo(destination);
            bytesWritten = FrameDataLength;
            return true;
        }

        foreach (H264RtpNalUnit unit in EnumerateNalUnits())
        {
            if (unit.IsStart)
            {
                H264RtpNalUnit.StartCode.CopyTo(destination[bytesWritten..]);
                bytesWritten += H264RtpNalUnit.StartCode.Length;
                destination[bytesWritten++] = unit.Header;
            }

            unit.Data.CopyTo(destination[bytesWritten..]);
            bytesWritten += unit.Data.Length;
        }

        return true;
    }
}

/// <summary>
/// One H.264 NAL unit of an RTP packet, or one fragment of a unit.
/// </summary>
public readonly ref struct H264RtpNalUnit
{
    internal H264RtpNalUnit(byte header, ReadOnlySpan<byte> data, bool isStart, bool isEnd)
    {
        Header = header;
        Data = data;
        IsStart = isStart;
        IsEnd = isEnd;
    }

    internal static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];

    /// <summary>Gets the NAL unit header; for a fragment, the header of the unit it is a part of.</summary>
    public byte Header { get; }

    /// <summary>Gets the NAL unit type.</summary>
    public H264NalUnitType Type => (H264NalUnitType)(Header & 0x1F);

    /// <summary>Gets the unit's bytes after its header, or the fragment's part of them.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Gets a value indicating whether the unit starts in this packet.</summary>
    public bool IsStart { get; }

    /// <summary>Gets a value indicating whether the unit ends in this packet.</summary>
    public bool IsEnd { get; }
}

/// <summary>
/// Enumerates the NAL units of an accepted H.264 payload. See <see cref="RtpVideoPacketInfo.EnumerateNalUnits"/>.
/// </summary>
public ref struct H264RtpNalUnitEnumerator
{
    private readonly ReadOnlySpan<byte> payload;
    private int next;

    // The payload has passed H264RtpDepacketizer.TryParse, so its lengths are not checked again.
    internal H264RtpNalUnitEnumerator(ReadOnlySpan<byte> payload)
    {
        this.payload = payload;
        next = 0;
        Current = default;
    }

    /// <summary>Gets the current unit.</summary>
    public H264RtpNalUnit Current { get; private set; }

    /// <summary>Returns this enumerator, so that it can be used in <c>foreach</c>.</summary>
    public readonly H264RtpNalUnitEnumerator GetEnumerator() => this;

    /// <summary>Advances to the next unit.</summary>
    public bool MoveNext()
    {
        if (next >= payload.Length)
        {
            return false;
        }

        switch ((H264NalUnitType)(payload[0] & 0x1F))
        {
            case H264NalUnitType.StapA:
                int at = next == 0 ? 1 : next;
                int length = (payload[at] << 8) | payload[at + 1];
                ReadOnlySpan<byte> unit = payload.Slice(at + 2, length);
                Current = new H264RtpNalUnit(unit[0], unit[1..], isStart: true, isEnd: true);
                next = at + 2 + length;
                break;

            case H264NalUnitType.FuA:
                byte header = (byte)((payload[0] & 0xE0) | (payload[1] & 0x1F));
                Current = new H264RtpNalUnit(header, payload[2..], (payload[1] & 0x80) != 0, (payload[1] & 0x40) != 0);
                next = payload.Length;
                break;

            default:
                Current = new H264RtpNalUnit(payload[0], payload[1..], isStart: true, isEnd: true);
                next = payload.Length;
                break;
        }

        return true;
    }
}
