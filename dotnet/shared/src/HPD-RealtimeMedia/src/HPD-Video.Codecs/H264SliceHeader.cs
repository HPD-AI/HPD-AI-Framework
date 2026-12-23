#nullable enable

namespace HPD.Video.Codecs;

/// <summary>The coding type of a slice (ITU-T H.264 Table 7-6).</summary>
public enum H264SliceType
{
    /// <summary>A P slice.</summary>
    P = 0,

    /// <summary>A B slice.</summary>
    B = 1,

    /// <summary>An I slice.</summary>
    I = 2,

    /// <summary>A switching P slice.</summary>
    Sp = 3,

    /// <summary>A switching I slice.</summary>
    Si = 4
}

/// <summary>
/// The start of a slice header (ITU-T H.264 section 7.3.3): what comes before the fields whose length depends on the
/// parameter sets.
/// </summary>
public readonly struct H264SliceHeader
{
    // Level 5.2 (Table A-1): MaxFS, the largest picture H264Sps accepts; an address is below it (section 7.4.3).
    private const int MaxFrameSizeInMacroblocks = 36_864;

    /// <summary>
    /// Gets <c>first_mb_in_slice</c>. Zero for the first slice of a picture, or, with separate colour planes, of one of its
    /// planes.
    /// </summary>
    public int FirstMacroblock { get; private init; }

    /// <summary>
    /// Gets the coding type, <c>slice_type</c> modulo 5. The values 5 to 9 add only that every slice of the picture has that
    /// type.
    /// </summary>
    public H264SliceType SliceType { get; private init; }

    /// <summary>Gets <c>pic_parameter_set_id</c> of the picture parameter set the slice uses.</summary>
    public int PpsId { get; private init; }

    /// <summary>
    /// Reads the start of a slice or IDR slice, without allocating. Only the bytes that hold these three fields are read, so
    /// the first fragment of a fragmented unit is enough.
    /// </summary>
    /// <param name="nalHeader">The NAL unit header byte, which a fragment carries apart from its data (RFC 6184 section 5.8).</param>
    /// <param name="data">The bytes after the header, with their emulation prevention bytes: all of them, or a leading part.</param>
    /// <param name="header">What they say.</param>
    /// <returns>
    /// False when the unit is not a slice of type 1 or 5, the data ends before the three fields do, or one is out of its
    /// range, which for an IDR slice excludes every type but I and SI.
    /// </returns>
    public static bool TryParse(byte nalHeader, ReadOnlySpan<byte> data, out H264SliceHeader header)
    {
        header = default;
        H264NalHeader nal = H264NalHeader.Parse(nalHeader);
        if (nal.ForbiddenZeroBit || nal.Type is not (H264NalUnitType.Slice or H264NalUnitType.Idr))
        {
            return false;
        }

        var reader = new H264BitReader(data);
        uint firstMacroblock = reader.ReadUnsignedExpGolomb();
        uint sliceType = reader.ReadUnsignedExpGolomb();
        uint ppsId = reader.ReadUnsignedExpGolomb();
        if (reader.Failed || firstMacroblock >= MaxFrameSizeInMacroblocks || sliceType > 9 || ppsId > 255)
        {
            return false;
        }

        var type = (H264SliceType)(sliceType % 5);
        if (nal.Type == H264NalUnitType.Idr && type is not (H264SliceType.I or H264SliceType.Si))
        {
            return false;
        }

        header = new H264SliceHeader { FirstMacroblock = (int)firstMacroblock, SliceType = type, PpsId = (int)ppsId };
        return true;
    }
}
