#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Puts an encoded frame together from the facts of its packets, in the order of their sequence numbers: the VP8 bytes after each
/// descriptor, or the H.264 NAL units as an Annex B byte stream, a four-byte start code and the header before each unit.
/// </summary>
/// <remarks>It allocates nothing. The caller has every packet of the frame, from its first to its last.</remarks>
/// <param name="destination">Receives the frame: the sum of its packets' <see cref="RtpVideoPacketInfo.MaxFrameDataLength"/> suffices.</param>
public ref struct RtpVideoFrameAssembly(Span<byte> destination)
{
    private readonly Span<byte> destination = destination;
    private H264NalUnitType open;

    /// <summary>Gets the bytes written so far.</summary>
    public int Length { get; private set; }

    /// <summary>Gets a value indicating whether what was added is whole: no unit of it waits for the rest of itself.</summary>
    public bool IsWhole { get; private set; } = true;

    /// <summary>Adds the next packet of the frame.</summary>
    /// <param name="packet">The packet's facts.</param>
    /// <returns>
    /// False when the packet does not go on where the last one ended, or the destination is too small. The frame is then of no use.
    /// </returns>
    public bool TryAdd(in RtpVideoPacketInfo packet)
    {
        if (destination.Length - Length < packet.MaxFrameDataLength)
        {
            return false;
        }

        if (packet.Encoding != VideoEncoding.H264)
        {
            packet.FrameData.CopyTo(destination[Length..]);
            Length += packet.FrameData.Length;
            return true;
        }

        foreach (H264RtpNalUnit unit in packet.EnumerateNalUnits())
        {
            // RFC 6184 section 5.8: the fragments of a unit follow each other, from the start bit to the end bit.
            if (unit.IsStart != IsWhole || (!IsWhole && unit.Type != open))
            {
                return false;
            }

            if (unit.IsStart)
            {
                H264RtpNalUnit.StartCode.CopyTo(destination[Length..]);
                Length += H264RtpNalUnit.StartCode.Length;
                destination[Length++] = unit.Header;
            }

            unit.Data.CopyTo(destination[Length..]);
            Length += unit.Data.Length;
            IsWhole = unit.IsEnd;
            open = unit.Type;
        }

        return true;
    }
}
