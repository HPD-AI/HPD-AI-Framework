#nullable enable

namespace HPD.Video.Codecs;

/// <summary>
/// What a sequence parameter set says about its stream (ITU-T H.264 section 7.3.2.1.1), read up to the cropping rectangle.
/// </summary>
public readonly struct H264Sps
{
    // Level 5.2 (Table A-1): MaxFS, and floor(sqrt(8 * MaxFS)) for either side.
    private const int MaxFrameSizeInMacroblocks = 36_864;
    private const int MaxDimensionInMacroblocks = 543;

    /// <summary>Gets <c>profile_idc</c>.</summary>
    public byte ProfileIdc { get; private init; }

    /// <summary>Gets the byte of the constraint flags, <c>constraint_set0_flag</c> in the highest bit.</summary>
    public byte ProfileIop { get; private init; }

    /// <summary>Gets <c>level_idc</c>.</summary>
    public byte LevelIdc { get; private init; }

    /// <summary>Gets <c>seq_parameter_set_id</c>.</summary>
    public int Id { get; private init; }

    /// <summary>
    /// Gets the profile class, or null when the profile bytes name none. For the Baseline, Main and Extended profiles
    /// <c>constraint_set4_flag</c> and <c>constraint_set5_flag</c> are not looked at.
    /// </summary>
    public H264Profile? Profile { get; private init; }

    /// <summary>Gets the level, or null when <see cref="LevelIdc"/> names none.</summary>
    public H264Level? Level { get; private init; }

    /// <summary>Gets <c>chroma_format_idc</c>: 0 for 4:0:0, 1 for 4:2:0, 2 for 4:2:2 and 3 for 4:4:4.</summary>
    public int ChromaFormatIdc { get; private init; }

    /// <summary>Gets <c>separate_colour_plane_flag</c>.</summary>
    public bool SeparateColourPlane { get; private init; }

    /// <summary>Gets the bits of a luma sample.</summary>
    public int BitDepthLuma { get; private init; }

    /// <summary>Gets the bits of a chroma sample.</summary>
    public int BitDepthChroma { get; private init; }

    /// <summary>Gets <c>pic_order_cnt_type</c>.</summary>
    public int PictureOrderCountType { get; private init; }

    /// <summary>Gets <c>max_num_ref_frames</c>.</summary>
    public int MaxReferenceFrames { get; private init; }

    /// <summary>Gets <c>frame_mbs_only_flag</c>: false for a stream that may be interlaced.</summary>
    public bool FrameMacroblocksOnly { get; private init; }

    /// <summary>
    /// Gets the width of the coded picture in luma samples, before cropping: <c>(pic_width_in_mbs_minus1 + 1) * 16</c>. A
    /// decoder sizes its buffers from this, so a limit on what a stream may make it allocate applies here.
    /// </summary>
    public int CodedWidth { get; private init; }

    /// <summary>
    /// Gets the height of the coded picture in luma samples, before cropping:
    /// <c>(2 - frame_mbs_only_flag) * (pic_height_in_map_units_minus1 + 1) * 16</c>.
    /// </summary>
    public int CodedHeight { get; private init; }

    /// <summary>Gets the width of the cropped picture in luma samples.</summary>
    public int Width { get; private init; }

    /// <summary>Gets the height of the cropped picture in luma samples.</summary>
    public int Height { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the pictures are 8-bit 4:2:0, the only format decoded here (I420 or NV12). The size
    /// is right for other formats too.
    /// </summary>
    public bool IsSupportedFormat => ChromaFormatIdc == 1 && !SeparateColourPlane && BitDepthLuma == 8 && BitDepthChroma == 8;

    /// <summary>Reads a sequence parameter set, without allocating.</summary>
    /// <param name="nalUnit">The NAL unit, header byte first, with its emulation prevention bytes.</param>
    /// <param name="sps">What it says.</param>
    /// <returns>
    /// False when the unit is not a sequence parameter set, is truncated, holds a value out of its range, or has a picture
    /// larger than level 5.2 allows.
    /// </returns>
    public static bool TryParse(ReadOnlySpan<byte> nalUnit, out H264Sps sps)
    {
        sps = default;
        if (nalUnit.IsEmpty)
        {
            return false;
        }

        H264NalHeader header = H264NalHeader.Parse(nalUnit[0]);
        if (header.ForbiddenZeroBit || header.Type != H264NalUnitType.Sps)
        {
            return false;
        }

        var reader = new H264BitReader(nalUnit[1..]);
        byte profileIdc = (byte)reader.ReadBits(8);
        byte profileIop = (byte)reader.ReadBits(8);
        byte levelIdc = (byte)reader.ReadBits(8);
        uint id = reader.ReadUnsignedExpGolomb();
        if (reader.Failed || id > 31)
        {
            return false;
        }

        uint chromaFormat = 1;
        uint bitDepthLumaMinus8 = 0;
        uint bitDepthChromaMinus8 = 0;
        bool separateColourPlane = false;
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chromaFormat = reader.ReadUnsignedExpGolomb();
            if (reader.Failed || chromaFormat > 3)
            {
                return false;
            }

            if (chromaFormat == 3)
            {
                separateColourPlane = reader.ReadFlag();
            }

            bitDepthLumaMinus8 = reader.ReadUnsignedExpGolomb();
            bitDepthChromaMinus8 = reader.ReadUnsignedExpGolomb();
            if (bitDepthLumaMinus8 > 6 || bitDepthChromaMinus8 > 6)
            {
                return false;
            }

            reader.ReadBit(); // qpprime_y_zero_transform_bypass_flag
            if (reader.ReadFlag() && !TrySkipScalingMatrix(ref reader, chromaFormat == 3 ? 12 : 8))
            {
                return false;
            }
        }

        if (reader.ReadUnsignedExpGolomb() > 12) // log2_max_frame_num_minus4
        {
            return false;
        }

        uint pictureOrderCountType = reader.ReadUnsignedExpGolomb();
        if (pictureOrderCountType == 0)
        {
            if (reader.ReadUnsignedExpGolomb() > 12) // log2_max_pic_order_cnt_lsb_minus4
            {
                return false;
            }
        }
        else if (pictureOrderCountType == 1)
        {
            reader.ReadBit(); // delta_pic_order_always_zero_flag
            reader.ReadSignedExpGolomb(); // offset_for_non_ref_pic
            reader.ReadSignedExpGolomb(); // offset_for_top_to_bottom_field
            uint cycle = reader.ReadUnsignedExpGolomb();
            if (cycle > 255)
            {
                return false;
            }

            for (int i = 0; i < cycle; i++)
            {
                reader.ReadSignedExpGolomb(); // offset_for_ref_frame
            }
        }
        else if (pictureOrderCountType != 2)
        {
            return false;
        }

        uint maxReferenceFrames = reader.ReadUnsignedExpGolomb();
        reader.ReadBit(); // gaps_in_frame_num_value_allowed_flag
        uint widthMinus1 = reader.ReadUnsignedExpGolomb();
        uint mapUnitsMinus1 = reader.ReadUnsignedExpGolomb();
        bool frameOnly = reader.ReadFlag();
        if (!frameOnly)
        {
            reader.ReadBit(); // mb_adaptive_frame_field_flag
        }

        reader.ReadBit(); // direct_8x8_inference_flag
        if (reader.Failed || maxReferenceFrames > 16 ||
            widthMinus1 >= MaxDimensionInMacroblocks || mapUnitsMinus1 >= MaxDimensionInMacroblocks)
        {
            return false;
        }

        int widthInMacroblocks = (int)widthMinus1 + 1;
        int heightInMacroblocks = (frameOnly ? 1 : 2) * ((int)mapUnitsMinus1 + 1);
        if (heightInMacroblocks > MaxDimensionInMacroblocks || widthInMacroblocks * heightInMacroblocks > MaxFrameSizeInMacroblocks)
        {
            return false;
        }

        long left = 0;
        long right = 0;
        long top = 0;
        long bottom = 0;
        if (reader.ReadFlag()) // frame_cropping_flag
        {
            left = reader.ReadUnsignedExpGolomb();
            right = reader.ReadUnsignedExpGolomb();
            top = reader.ReadUnsignedExpGolomb();
            bottom = reader.ReadUnsignedExpGolomb();
        }

        if (reader.Failed)
        {
            return false;
        }

        // CropUnitX and CropUnitY, section 7.4.2.1.1, from ChromaArrayType.
        uint chromaArrayType = separateColourPlane ? 0 : chromaFormat;
        int cropUnitX = chromaArrayType is 1 or 2 ? 2 : 1;
        int cropUnitY = (chromaArrayType == 1 ? 2 : 1) * (frameOnly ? 1 : 2);
        long width = (widthInMacroblocks * 16L) - (cropUnitX * (left + right));
        long height = (heightInMacroblocks * 16L) - (cropUnitY * (top + bottom));
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        sps = new H264Sps
        {
            ProfileIdc = profileIdc,
            ProfileIop = profileIop,
            LevelIdc = levelIdc,
            Id = (int)id,
            Profile = ClassifyProfile(profileIdc, profileIop),
            Level = H264Levels.TryRead(profileIdc, profileIop, levelIdc, out H264Level level) ? level : null,
            ChromaFormatIdc = (int)chromaFormat,
            SeparateColourPlane = separateColourPlane,
            BitDepthLuma = 8 + (int)bitDepthLumaMinus8,
            BitDepthChroma = 8 + (int)bitDepthChromaMinus8,
            PictureOrderCountType = (int)pictureOrderCountType,
            MaxReferenceFrames = (int)maxReferenceFrames,
            FrameMacroblocksOnly = frameOnly,
            CodedWidth = widthInMacroblocks * 16,
            CodedHeight = heightInMacroblocks * 16,
            Width = (int)width,
            Height = (int)height,
        };
        return true;
    }

    // In a sequence parameter set of the Baseline, Main or Extended profile, constraint_set4_flag and constraint_set5_flag
    // say more about the stream (OpenH264 sets both on Main) and change no profile class, so they are left out of the table
    // lookup, which in an fmtp value wants them zero. In the High profile they are what makes Constrained High.
    private static H264Profile? ClassifyProfile(byte profileIdc, byte profileIop)
    {
        int mask = profileIdc is 0x42 or 0x4D or 0x58 ? 0xF3 : 0xFF;
        return H264Profiles.TryClassify(profileIdc, (byte)(profileIop & mask), out H264Profile profile) ? profile : null;
    }

    // seq_scaling_list_present_flag and scaling_list(), sections 7.3.2.1.1 and 7.3.2.1.1.1: read and discarded.
    private static bool TrySkipScalingMatrix(ref H264BitReader reader, int lists)
    {
        for (int list = 0; list < lists; list++)
        {
            if (!reader.ReadFlag())
            {
                continue;
            }

            int size = list < 6 ? 16 : 64;
            int lastScale = 8;
            int nextScale = 8;
            for (int i = 0; i < size && nextScale != 0; i++)
            {
                long delta = reader.ReadSignedExpGolomb();
                if (reader.Failed || delta is < -128 or > 127)
                {
                    return false;
                }

                nextScale = (lastScale + (int)delta + 256) % 256;
                if (nextScale != 0)
                {
                    lastScale = nextScale;
                }
            }
        }

        return !reader.Failed;
    }
}
