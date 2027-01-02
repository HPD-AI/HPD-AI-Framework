#nullable enable

namespace HPD.Video.Codecs;

/// <summary>
/// Identifies an encoded video representation.
/// </summary>
public enum VideoEncoding
{
    /// <summary>VP8 (RFC 6386).</summary>
    Vp8 = 1,

    /// <summary>H.264 (ITU-T H.264).</summary>
    H264 = 2,

    /// <summary>VP9 (the VP9 Bitstream and Decoding Process Specification).</summary>
    Vp9 = 3,

    /// <summary>AV1 (the AV1 Bitstream and Decoding Process Specification).</summary>
    Av1 = 4
}

/// <summary>
/// The H.264 profile classes that are negotiated (RFC 6184 section 8.1, Table 5).
/// </summary>
public enum H264Profile
{
    /// <summary>Baseline.</summary>
    Baseline = 1,

    /// <summary>Constrained Baseline: the tools Baseline and Main share.</summary>
    ConstrainedBaseline = 2,

    /// <summary>Main.</summary>
    Main = 3,

    /// <summary>High.</summary>
    High = 4,

    /// <summary>Constrained High: High without interlacing or B slices.</summary>
    ConstrainedHigh = 5,

    /// <summary>High 4:4:4 Predictive.</summary>
    PredictiveHigh444 = 6
}

/// <summary>
/// The levels of ITU-T H.264 Annex A, Table A-1. The values ascend with the level, level 1b between levels 1 and 1.1.
/// </summary>
public enum H264Level
{
    /// <summary>Level 1.</summary>
    Level1 = 1,

    /// <summary>Level 1b.</summary>
    Level1b = 2,

    /// <summary>Level 1.1.</summary>
    Level1_1 = 3,

    /// <summary>Level 1.2.</summary>
    Level1_2 = 4,

    /// <summary>Level 1.3.</summary>
    Level1_3 = 5,

    /// <summary>Level 2.</summary>
    Level2 = 6,

    /// <summary>Level 2.1.</summary>
    Level2_1 = 7,

    /// <summary>Level 2.2.</summary>
    Level2_2 = 8,

    /// <summary>Level 3.</summary>
    Level3 = 9,

    /// <summary>Level 3.1.</summary>
    Level3_1 = 10,

    /// <summary>Level 3.2.</summary>
    Level3_2 = 11,

    /// <summary>Level 4.</summary>
    Level4 = 12,

    /// <summary>Level 4.1.</summary>
    Level4_1 = 13,

    /// <summary>Level 4.2.</summary>
    Level4_2 = 14,

    /// <summary>Level 5.</summary>
    Level5 = 15,

    /// <summary>Level 5.1.</summary>
    Level5_1 = 16,

    /// <summary>Level 5.2.</summary>
    Level5_2 = 17,

    /// <summary>Level 6.</summary>
    Level6 = 18,

    /// <summary>Level 6.1.</summary>
    Level6_1 = 19,

    /// <summary>Level 6.2.</summary>
    Level6_2 = 20
}

/// <summary>
/// The RTP packetization mode of H.264 (RFC 6184 section 5.4). The interleaved mode is not supported.
/// </summary>
public enum H264PacketizationMode
{
    /// <summary>Mode 0: each packet carries one NAL unit.</summary>
    SingleNal = 0,

    /// <summary>Mode 1: NAL units are aggregated and fragmented, in decoding order.</summary>
    NonInterleaved = 1
}

/// <summary>
/// The negotiated parameters of an H.264 stream.
/// </summary>
public readonly record struct H264Parameters
{
    /// <summary>Gets the profile class.</summary>
    public required H264Profile Profile { get; init; }

    /// <summary>Gets the level.</summary>
    public required H264Level Level { get; init; }

    /// <summary>Gets the packetization mode.</summary>
    public required H264PacketizationMode Mode { get; init; }

    /// <summary>Gets a value indicating whether each direction may use its own level (RFC 6184 <c>level-asymmetry-allowed</c>).</summary>
    public bool LevelAsymmetryAllowed { get; init; }
}

/// <summary>
/// Describes encoded video after negotiation or container parsing.
/// </summary>
public readonly record struct EncodedVideoFormat
{
    /// <summary>Gets the encoded video representation.</summary>
    public required VideoEncoding Encoding { get; init; }

    /// <summary>Gets the parameters of an H.264 stream; null for other encodings.</summary>
    public H264Parameters? H264 { get; init; }
}

/// <summary>
/// Reads and writes the profile bytes of H.264 <c>profile-level-id</c> and sequence parameter sets.
/// </summary>
public static class H264Profiles
{
    /// <summary>
    /// Names the profile class of a <c>profile_idc</c> and its constraint byte (<c>profile-iop</c>), as RFC 6184 Table 5 does,
    /// with Constrained High added.
    /// </summary>
    /// <param name="profileIdc">The <c>profile_idc</c> byte.</param>
    /// <param name="profileIop">The byte that holds <c>constraint_set0_flag</c> in its highest bit.</param>
    /// <param name="profile">The profile class.</param>
    /// <returns>False when the bytes name no class in this table.</returns>
    public static bool TryClassify(byte profileIdc, byte profileIop, out H264Profile profile)
    {
        // Each row: profile_idc, the constraint bits that matter, and their required values. The four low bits
        // (constraint_set4, constraint_set5 and the reserved bits) must be zero.
        H264Profile? found = profileIdc switch
        {
            0x42 when Matches(profileIop, 0b0100_1111, 0b0100_0000) => H264Profile.ConstrainedBaseline,
            0x4D when Matches(profileIop, 0b1000_1111, 0b1000_0000) => H264Profile.ConstrainedBaseline,
            0x58 when Matches(profileIop, 0b1100_1111, 0b1100_0000) => H264Profile.ConstrainedBaseline,
            0x42 when Matches(profileIop, 0b0100_1111, 0) => H264Profile.Baseline,
            0x58 when Matches(profileIop, 0b1100_1111, 0b1000_0000) => H264Profile.Baseline,
            0x4D when Matches(profileIop, 0b1010_1111, 0) => H264Profile.Main,
            0x64 when profileIop == 0x00 => H264Profile.High,
            0x64 when profileIop == 0x0C => H264Profile.ConstrainedHigh,
            0xF4 when profileIop == 0x00 => H264Profile.PredictiveHigh444,
            _ => null,
        };

        profile = found.GetValueOrDefault();
        return found is not null;

        static bool Matches(byte value, int mask, int expected) => (value & mask) == expected;
    }
}

/// <summary>
/// Converts between H.264 levels, <c>level_idc</c> bytes and the limits of ITU-T H.264 Annex A.
/// </summary>
public static class H264Levels
{
    private const byte ConstraintSet3 = 0x10;

    /// <summary>
    /// Reads a level from the three bytes of a <c>profile-level-id</c> or of a sequence parameter set. Level 1b is
    /// <c>level_idc</c> 11 with <c>constraint_set3_flag</c> for the Baseline, Main and Extended profiles, and <c>level_idc</c>
    /// 9 for the others.
    /// </summary>
    /// <param name="profileIdc">The <c>profile_idc</c> byte.</param>
    /// <param name="profileIop">The byte that holds the constraint flags.</param>
    /// <param name="levelIdc">The <c>level_idc</c> byte.</param>
    /// <param name="level">The level.</param>
    /// <returns>False when <paramref name="levelIdc"/> names no level of Table A-1.</returns>
    public static bool TryRead(byte profileIdc, byte profileIop, byte levelIdc, out H264Level level)
    {
        H264Level? found = levelIdc switch
        {
            9 => H264Level.Level1b,
            10 => H264Level.Level1,
            11 => profileIdc is 66 or 77 or 88 && (profileIop & ConstraintSet3) != 0 ? H264Level.Level1b : H264Level.Level1_1,
            12 => H264Level.Level1_2,
            13 => H264Level.Level1_3,
            20 => H264Level.Level2,
            21 => H264Level.Level2_1,
            22 => H264Level.Level2_2,
            30 => H264Level.Level3,
            31 => H264Level.Level3_1,
            32 => H264Level.Level3_2,
            40 => H264Level.Level4,
            41 => H264Level.Level4_1,
            42 => H264Level.Level4_2,
            50 => H264Level.Level5,
            51 => H264Level.Level5_1,
            52 => H264Level.Level5_2,
            60 => H264Level.Level6,
            61 => H264Level.Level6_1,
            62 => H264Level.Level6_2,
            _ => null,
        };

        level = found.GetValueOrDefault();
        return found is not null;
    }

    // Table A-1: MaxMBPS (macroblocks per second), MaxFS (macroblocks) and MaxBR (units of cpbBrVclFactor bit/s).
    internal static (long MaxMacroblocksPerSecond, int MaxFrameSize, long MaxBitrate) LimitsOf(H264Level level) => level switch
    {
        H264Level.Level1 => (1_485, 99, 64),
        H264Level.Level1b => (1_485, 99, 128),
        H264Level.Level1_1 => (3_000, 396, 192),
        H264Level.Level1_2 => (6_000, 396, 384),
        H264Level.Level1_3 => (11_880, 396, 768),
        H264Level.Level2 => (11_880, 396, 2_000),
        H264Level.Level2_1 => (19_800, 792, 4_000),
        H264Level.Level2_2 => (20_250, 1_620, 4_000),
        H264Level.Level3 => (40_500, 1_620, 10_000),
        H264Level.Level3_1 => (108_000, 3_600, 14_000),
        H264Level.Level3_2 => (216_000, 5_120, 20_000),
        H264Level.Level4 => (245_760, 8_192, 20_000),
        H264Level.Level4_1 => (245_760, 8_192, 50_000),
        H264Level.Level4_2 => (522_240, 8_704, 50_000),
        H264Level.Level5 => (589_824, 22_080, 135_000),
        H264Level.Level5_1 => (983_040, 36_864, 240_000),
        H264Level.Level5_2 => (2_073_600, 36_864, 240_000),
        H264Level.Level6 => (4_177_920, 139_264, 240_000),
        H264Level.Level6_1 => (8_355_840, 139_264, 480_000),
        H264Level.Level6_2 => (16_711_680, 139_264, 800_000),
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown H.264 level."),
    };
}
