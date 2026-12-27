#nullable enable

namespace HPD.Video.Codecs;

/// <summary>
/// The identifiers of a picture parameter set (ITU-T H.264 section 7.3.2.2).
/// </summary>
public readonly struct H264Pps
{
    /// <summary>Gets <c>pic_parameter_set_id</c>.</summary>
    public int Id { get; private init; }

    /// <summary>Gets the <c>seq_parameter_set_id</c> of the sequence parameter set it refers to.</summary>
    public int SpsId { get; private init; }

    /// <summary>Reads a picture parameter set's identifiers, without allocating.</summary>
    /// <param name="nalUnit">The NAL unit, header byte first, with its emulation prevention bytes.</param>
    /// <param name="pps">The identifiers.</param>
    /// <returns>False when the unit is not a picture parameter set, is truncated, or an identifier is out of range.</returns>
    public static bool TryParse(ReadOnlySpan<byte> nalUnit, out H264Pps pps)
    {
        pps = default;
        if (nalUnit.IsEmpty)
        {
            return false;
        }

        H264NalHeader header = H264NalHeader.Parse(nalUnit[0]);
        if (header.ForbiddenZeroBit || header.Type != H264NalUnitType.Pps)
        {
            return false;
        }

        var reader = new H264BitReader(nalUnit[1..]);
        uint id = reader.ReadUnsignedExpGolomb();
        uint spsId = reader.ReadUnsignedExpGolomb();
        if (reader.Failed || id > 255 || spsId > 31)
        {
            return false;
        }

        pps = new H264Pps { Id = (int)id, SpsId = (int)spsId };
        return true;
    }
}
