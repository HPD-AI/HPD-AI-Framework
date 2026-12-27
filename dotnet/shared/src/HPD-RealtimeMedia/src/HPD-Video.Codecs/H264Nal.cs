#nullable enable

namespace HPD.Video.Codecs;

/// <summary>
/// The NAL unit types of H.264 (ITU-T H.264 Table 7-1) and of its RTP payload format (RFC 6184 Table 1).
/// </summary>
public enum H264NalUnitType
{
    /// <summary>Unspecified.</summary>
    Unspecified = 0,

    /// <summary>A slice of a picture that is not an IDR picture.</summary>
    Slice = 1,

    /// <summary>Slice data partition A.</summary>
    PartitionA = 2,

    /// <summary>Slice data partition B.</summary>
    PartitionB = 3,

    /// <summary>Slice data partition C.</summary>
    PartitionC = 4,

    /// <summary>A slice of an IDR picture.</summary>
    Idr = 5,

    /// <summary>Supplemental enhancement information.</summary>
    Sei = 6,

    /// <summary>A sequence parameter set.</summary>
    Sps = 7,

    /// <summary>A picture parameter set.</summary>
    Pps = 8,

    /// <summary>An access unit delimiter.</summary>
    AccessUnitDelimiter = 9,

    /// <summary>End of a sequence.</summary>
    EndOfSequence = 10,

    /// <summary>End of the stream.</summary>
    EndOfStream = 11,

    /// <summary>Filler data.</summary>
    FillerData = 12,

    /// <summary>RTP single-time aggregation packet A.</summary>
    StapA = 24,

    /// <summary>RTP single-time aggregation packet B.</summary>
    StapB = 25,

    /// <summary>RTP multi-time aggregation packet with a 16-bit offset.</summary>
    Mtap16 = 26,

    /// <summary>RTP multi-time aggregation packet with a 24-bit offset.</summary>
    Mtap24 = 27,

    /// <summary>RTP fragmentation unit A.</summary>
    FuA = 28,

    /// <summary>RTP fragmentation unit B.</summary>
    FuB = 29
}

/// <summary>
/// The one-byte header of a NAL unit.
/// </summary>
/// <param name="ForbiddenZeroBit">The F bit, set only when the unit is damaged.</param>
/// <param name="ReferenceIdc">The <c>nal_ref_idc</c> (NRI), from 0 to 3; zero when nothing refers to the unit.</param>
/// <param name="Type">The NAL unit type, from 0 to 31.</param>
public readonly record struct H264NalHeader(bool ForbiddenZeroBit, byte ReferenceIdc, H264NalUnitType Type)
{
    /// <summary>Reads a header byte.</summary>
    public static H264NalHeader Parse(byte header) =>
        new((header & 0x80) != 0, (byte)((header >> 5) & 0x3), (H264NalUnitType)(header & 0x1F));

    /// <summary>Writes the header byte.</summary>
    public byte ToByte() => (byte)((ForbiddenZeroBit ? 0x80 : 0) | ((ReferenceIdc & 0x3) << 5) | ((int)Type & 0x1F));
}

/// <summary>
/// Reads NAL units without allocating: the Annex B byte stream and emulation prevention.
/// </summary>
public static class H264Nal
{
    /// <summary>
    /// Enumerates the NAL units of an Annex B byte stream (ITU-T H.264 Annex B). Start codes of three and four bytes are
    /// accepted; the zero bytes that trail a unit belong to the byte stream and not to the unit; bytes before the first start
    /// code, and empty units, are skipped.
    /// </summary>
    public static H264AnnexBEnumerator EnumerateAnnexB(ReadOnlySpan<byte> data) => new(data);

    /// <summary>
    /// Removes the emulation prevention bytes of a NAL unit: every <c>03</c> that follows two zero bytes (ITU-T H.264
    /// section 7.4.1).
    /// </summary>
    /// <param name="source">The bytes as they are in the unit.</param>
    /// <param name="destination">Receives the bytes without them; at most as long as <paramref name="source"/> is needed.</param>
    /// <param name="bytesWritten">The bytes written.</param>
    /// <returns>False when <paramref name="destination"/> is too small.</returns>
    public static bool TryRemoveEmulationPrevention(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        int written = 0;
        int zeros = 0;
        foreach (byte value in source)
        {
            if (zeros >= 2 && value == 0x03)
            {
                zeros = 0;
                continue;
            }

            if (written == destination.Length)
            {
                bytesWritten = written;
                return false;
            }

            destination[written++] = value;
            zeros = value == 0 ? zeros + 1 : 0;
        }

        bytesWritten = written;
        return true;
    }
}

/// <summary>
/// Enumerates the NAL units of an Annex B byte stream as spans of it. See <see cref="H264Nal.EnumerateAnnexB"/>.
/// </summary>
public ref struct H264AnnexBEnumerator
{
    private readonly ReadOnlySpan<byte> data;
    private int next;
    private int start;
    private int length;

    internal H264AnnexBEnumerator(ReadOnlySpan<byte> data)
    {
        this.data = data;
        int first = data.IndexOf(StartCode);
        next = first < 0 ? data.Length : first + 3;
        start = 0;
        length = 0;
    }

    private static ReadOnlySpan<byte> StartCode => [0, 0, 1];

    /// <summary>Gets the current NAL unit, header byte first.</summary>
    public readonly ReadOnlySpan<byte> Current => data.Slice(start, length);

    /// <summary>Gets where the current unit begins in the data.</summary>
    public readonly int CurrentOffset => start;

    /// <summary>Returns this enumerator, so that it can be used in <c>foreach</c>.</summary>
    public readonly H264AnnexBEnumerator GetEnumerator() => this;

    /// <summary>Advances to the next NAL unit.</summary>
    public bool MoveNext()
    {
        while (next < data.Length)
        {
            int begin = next;
            int found = data[begin..].IndexOf(StartCode);
            int end = found < 0 ? data.Length : begin + found;
            next = found < 0 ? data.Length : end + 3;

            // Trailing zero bytes, and the first byte of a four-byte start code.
            end = begin + data[begin..end].LastIndexOfAnyExcept((byte)0) + 1;
            if (end > begin)
            {
                start = begin;
                length = end - begin;
                return true;
            }
        }

        start = 0;
        length = 0;
        return false;
    }
}
