#nullable enable

using System.Globalization;
using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Sdp;

/// <summary>
/// The negotiated parameters of an H.264 fmtp (RFC 6184 section 8.1), with the bytes of its <c>profile-level-id</c>.
/// </summary>
internal readonly struct H264Fmtp
{
    private const byte ConstraintSet3 = 0x10;

    private H264Fmtp(byte profileIdc, byte profileIop, byte levelIdc, H264Parameters parameters, bool hasProfileLevelId)
    {
        ProfileIdc = profileIdc;
        ProfileIop = profileIop;
        LevelIdc = levelIdc;
        Parameters = parameters;
        HasProfileLevelId = hasProfileLevelId;
    }

    public byte ProfileIdc { get; }

    public byte ProfileIop { get; }

    public byte LevelIdc { get; }

    public H264Parameters Parameters { get; }

    public bool HasProfileLevelId { get; }

    public H264Profile Profile => Parameters.Profile;

    public H264Level Level => Parameters.Level;

    public H264PacketizationMode Mode => Parameters.Mode;

    /// <summary>
    /// Reads an fmtp. False for a <c>profile-level-id</c> that is not six hexadecimal digits or names no profile class or
    /// level, and for a <c>packetization-mode</c> other than 0 or 1.
    /// </summary>
    public static bool TryRead(string? fmtp, out H264Fmtp result)
    {
        result = default;

        H264PacketizationMode mode = H264PacketizationMode.SingleNal;
        if (SdpFormatText.TryGetParameter(fmtp, "packetization-mode", out ReadOnlySpan<char> modeText))
        {
            if (modeText is "1")
            {
                mode = H264PacketizationMode.NonInterleaved;
            }
            else if (modeText is not "0")
            {
                return false;
            }
        }

        // RFC 6184 section 8.1: an absent profile-level-id is the Baseline profile at level 1.
        byte profileIdc = 0x42;
        byte profileIop = 0x00;
        byte levelIdc = 0x0A;
        bool present = SdpFormatText.TryGetParameter(fmtp, "profile-level-id", out ReadOnlySpan<char> id);
        if (present)
        {
            if (id.Length != 6 ||
                !byte.TryParse(id[..2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out profileIdc) ||
                !byte.TryParse(id.Slice(2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out profileIop) ||
                !byte.TryParse(id[4..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out levelIdc))
            {
                return false;
            }
        }

        if (!H264Profiles.TryClassify(profileIdc, profileIop, out H264Profile profile) ||
            !H264Levels.TryRead(profileIdc, profileIop, levelIdc, out H264Level level))
        {
            return false;
        }

        bool asymmetry = SdpFormatText.TryGetParameter(fmtp, "level-asymmetry-allowed", out ReadOnlySpan<char> allowed) && allowed is "1";
        result = new H264Fmtp(
            profileIdc,
            profileIop,
            levelIdc,
            new H264Parameters { Profile = profile, Level = level, Mode = mode, LevelAsymmetryAllowed = asymmetry },
            present);
        return true;
    }

    /// <summary>
    /// The level of one direction (RFC 6184 section 8.2.2): <paramref name="asymmetric"/>, the receiver's own level, when
    /// both sides allow asymmetry, and the lower of the two levels otherwise.
    /// </summary>
    public static H264Level CommonLevel(in H264Fmtp one, in H264Fmtp other, H264Level asymmetric) =>
        one.Parameters.LevelAsymmetryAllowed && other.Parameters.LevelAsymmetryAllowed
            ? asymmetric
            : (H264Level)Math.Min((int)one.Level, (int)other.Level);

    /// <summary>
    /// Writes these profile bytes at a level. The bytes stay as they are, except that <c>constraint_set3_flag</c> of the
    /// Baseline, Main and Extended profiles, which tells level 1b from level 1.1, follows a changed level.
    /// </summary>
    public string ProfileLevelIdAt(H264Level level)
    {
        byte iop = ProfileIop;
        byte levelIdc = LevelIdc;
        if (level != Level)
        {
            bool flagged = ProfileIdc is 0x42 or 0x4D or 0x58;
            if (flagged && level == H264Level.Level1b)
            {
                iop |= ConstraintSet3;
            }
            else if (flagged && (level == H264Level.Level1_1 || Level == H264Level.Level1b))
            {
                iop &= unchecked((byte)~ConstraintSet3);
            }

            levelIdc = level == H264Level.Level1b ? (flagged ? (byte)11 : (byte)9) : LevelIdcOf(level);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{ProfileIdc:x2}{iop:x2}{levelIdc:x2}");
    }

    private static byte LevelIdcOf(H264Level level) => level switch
    {
        H264Level.Level1 => 10,
        H264Level.Level1_1 => 11,
        H264Level.Level1_2 => 12,
        H264Level.Level1_3 => 13,
        H264Level.Level2 => 20,
        H264Level.Level2_1 => 21,
        H264Level.Level2_2 => 22,
        H264Level.Level3 => 30,
        H264Level.Level3_1 => 31,
        H264Level.Level3_2 => 32,
        H264Level.Level4 => 40,
        H264Level.Level4_1 => 41,
        H264Level.Level4_2 => 42,
        H264Level.Level5 => 50,
        H264Level.Level5_1 => 51,
        H264Level.Level5_2 => 52,
        H264Level.Level6 => 60,
        H264Level.Level6_1 => 61,
        H264Level.Level6_2 => 62,
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown H.264 level."),
    };
}
