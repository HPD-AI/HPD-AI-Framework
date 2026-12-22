#nullable enable

namespace HPD.Video.Codecs.Tests;

/// <summary>A sequence parameter set to write, by ITU-T H.264 section 7.3.2.1.1. The defaults are a 640x368 Baseline stream.</summary>
internal sealed record SpsSpec
{
    public byte ProfileIdc { get; init; } = 66;

    public byte ProfileIop { get; init; } = 0xC0;

    public byte LevelIdc { get; init; } = 31;

    public uint Id { get; init; }

    public uint ChromaFormat { get; init; } = 1;

    public bool SeparateColourPlane { get; init; }

    public uint BitDepthLumaMinus8 { get; init; }

    public uint BitDepthChromaMinus8 { get; init; }

    /// <summary>Which scaling lists are present; null writes no scaling matrix.</summary>
    public bool[]? ScalingLists { get; init; }

    public int ScalingDelta { get; init; } = 1;

    public uint Log2MaxFrameNumMinus4 { get; init; }

    public uint PicOrderCountType { get; init; } = 2;

    public uint Log2MaxPocLsbMinus4 { get; init; }

    public int[] RefFrameOffsets { get; init; } = [];

    public uint MaxRefFrames { get; init; } = 1;

    public uint WidthInMbs { get; init; } = 40;

    public uint HeightInMapUnits { get; init; } = 23;

    public bool FrameMbsOnly { get; init; } = true;

    public (uint Left, uint Right, uint Top, uint Bottom)? Crop { get; init; }

    public byte[] Build()
    {
        var writer = new NalBitWriter().Bits(ProfileIdc, 8).Bits(ProfileIop, 8).Bits(LevelIdc, 8).Ue(Id);
        if (ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            writer.Ue(ChromaFormat);
            if (ChromaFormat == 3)
            {
                writer.Flag(SeparateColourPlane);
            }

            writer.Ue(BitDepthLumaMinus8).Ue(BitDepthChromaMinus8).Flag(false).Flag(ScalingLists is not null);
            if (ScalingLists is not null)
            {
                for (int list = 0; list < (ChromaFormat == 3 ? 12 : 8); list++)
                {
                    bool present = list < ScalingLists.Length && ScalingLists[list];
                    writer.Flag(present);
                    if (present)
                    {
                        // A constant delta never brings nextScale to zero within a list, so every entry is coded.
                        for (int i = 0; i < (list < 6 ? 16 : 64); i++)
                        {
                            writer.Se(ScalingDelta);
                        }
                    }
                }
            }
        }

        writer.Ue(Log2MaxFrameNumMinus4).Ue(PicOrderCountType);
        if (PicOrderCountType == 0)
        {
            writer.Ue(Log2MaxPocLsbMinus4);
        }
        else if (PicOrderCountType == 1)
        {
            writer.Flag(false).Se(-2).Se(1).Ue((uint)RefFrameOffsets.Length);
            foreach (int offset in RefFrameOffsets)
            {
                writer.Se(offset);
            }
        }

        writer.Ue(MaxRefFrames).Flag(false).Ue(WidthInMbs - 1).Ue(HeightInMapUnits - 1).Flag(FrameMbsOnly);
        if (!FrameMbsOnly)
        {
            writer.Flag(false);
        }

        writer.Flag(true).Flag(Crop is not null);
        if (Crop is { } crop)
        {
            writer.Ue(crop.Left).Ue(crop.Right).Ue(crop.Top).Ue(crop.Bottom);
        }

        return writer.Flag(false).ToNalUnit(0x67);
    }
}
