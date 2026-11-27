#nullable enable

using System.Globalization;
using System.Text;

namespace HPD.Media.WebRTC;

/// <summary>
/// The SASLprep profile of stringprep (RFC 4013), which STUN and TURN apply to the password of a
/// long-term credential before deriving its key (RFC 5389 section 15.4).
/// </summary>
/// <remarks>
/// <para>
/// Mapping (RFC 3454 tables C.1.2 to space, B.1 to nothing), NFKC normalization, the prohibited
/// output tables C.1.2 to C.9, and the bidirectional rule are applied. Unassigned code points are
/// refused, as for stored strings. Two approximations are deliberate: "unassigned" and "left-to-right"
/// (table D.2) follow the Unicode data of the running .NET version rather than Unicode 3.2.
/// </para>
/// <para>
/// ASCII input needs only the control-character check, so it never depends on normalization. If the
/// runtime cannot normalize (invariant globalization without normalization data), non-ASCII input is
/// refused rather than passed through unprepared.
/// </para>
/// </remarks>
public static class StunSaslPrep
{
    /// <summary>Prepares a string, or returns false when it contains prohibited output.</summary>
    public static bool TryPrepare(string value, out string prepared)
    {
        ArgumentNullException.ThrowIfNull(value);
        prepared = string.Empty;
        if (IsAscii(value))
        {
            foreach (char c in value)
            {
                if (c < 0x20 || c == 0x7F)
                {
                    return false;
                }
            }

            prepared = value;
            return true;
        }

        var mapped = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(i), out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done)
            {
                // A lone surrogate (table C.5).
                return false;
            }

            i += consumed;
            if (IsNonAsciiSpace(rune.Value))
            {
                mapped.Append(' ');
            }
            else if (!IsMappedToNothing(rune.Value))
            {
                mapped.Append(rune.ToString());
            }
        }

        string normalized;
        try
        {
            normalized = mapped.ToString().Normalize(NormalizationForm.FormKC);
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }

        bool hasRandAL = false;
        bool hasL = false;
        bool firstRandAL = false;
        bool lastRandAL = false;
        bool first = true;
        foreach (Rune rune in normalized.EnumerateRunes())
        {
            int cp = rune.Value;
            if (IsProhibited(cp) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherNotAssigned)
            {
                return false;
            }

            bool randAL = IsRandAL(cp);
            hasRandAL |= randAL;
            hasL |= !randAL && Rune.IsLetter(rune);
            if (first)
            {
                firstRandAL = randAL;
                first = false;
            }

            lastRandAL = randAL;
        }

        // RFC 3454 section 6: right-to-left text must not mix in left-to-right letters, and must
        // start and end with a right-to-left character.
        if (hasRandAL && (hasL || !firstRandAL || !lastRandAL))
        {
            return false;
        }

        prepared = normalized;
        return true;
    }

    private static bool IsAscii(string value)
    {
        foreach (char c in value)
        {
            if (c > 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    // RFC 3454 table C.1.2.
    private static bool IsNonAsciiSpace(int cp) =>
        cp is 0x00A0 or 0x1680 or (>= 0x2000 and <= 0x200B) or 0x202F or 0x205F or 0x3000;

    // RFC 3454 table B.1.
    private static bool IsMappedToNothing(int cp) =>
        cp is 0x00AD or 0x034F or 0x1806 or (>= 0x180B and <= 0x180D) or (>= 0x200B and <= 0x200D) or 0x2060 or
            (>= 0xFE00 and <= 0xFE0F) or 0xFEFF;

    // RFC 3454 tables C.1.2 through C.9, as RFC 4013 section 2.3 lists them.
    private static bool IsProhibited(int cp) =>
        IsNonAsciiSpace(cp) ||
        cp < 0x20 || cp == 0x7F ||                                                         // C.2.1
        (cp >= 0x80 && cp <= 0x9F) || cp is 0x06DD or 0x070F or 0x180E or 0x200C or 0x200D or
            0x2028 or 0x2029 or (>= 0x2060 and <= 0x2063) or (>= 0x206A and <= 0x206F) or 0xFEFF or
            (>= 0xFFF9 and <= 0xFFFC) or (>= 0x1D173 and <= 0x1D17A) ||                    // C.2.2
        (cp >= 0xE000 && cp <= 0xF8FF) || (cp >= 0xF0000 && cp <= 0xFFFFD) ||
            (cp >= 0x100000 && cp <= 0x10FFFD) ||                                          // C.3
        (cp >= 0xFDD0 && cp <= 0xFDEF) || (cp & 0xFFFE) == 0xFFFE ||                       // C.4
        (cp >= 0xD800 && cp <= 0xDFFF) ||                                                  // C.5
        (cp >= 0xFFF9 && cp <= 0xFFFD) ||                                                  // C.6
        (cp >= 0x2FF0 && cp <= 0x2FFB) ||                                                  // C.7
        cp is 0x0340 or 0x0341 or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) ||          // C.8
        cp == 0xE0001 || (cp >= 0xE0020 && cp <= 0xE007F);                                 // C.9

    // RFC 3454 table D.1 (characters with bidirectional property R or AL).
    private static bool IsRandAL(int cp) =>
        cp is 0x05BE or 0x05C0 or 0x05C3 or (>= 0x05D0 and <= 0x05EA) or (>= 0x05F0 and <= 0x05F4) or
            0x061B or 0x061F or (>= 0x0621 and <= 0x063A) or (>= 0x0640 and <= 0x064A) or
            (>= 0x066D and <= 0x066F) or (>= 0x0671 and <= 0x06D5) or 0x06DD or (>= 0x06E5 and <= 0x06E6) or
            (>= 0x06FA and <= 0x06FE) or (>= 0x0700 and <= 0x070D) or 0x0710 or (>= 0x0712 and <= 0x072C) or
            (>= 0x0780 and <= 0x07A5) or 0x07B1 or 0x200F or 0xFB1D or (>= 0xFB1F and <= 0xFB28) or
            (>= 0xFB2A and <= 0xFB36) or (>= 0xFB38 and <= 0xFB3C) or 0xFB3E or (>= 0xFB40 and <= 0xFB41) or
            (>= 0xFB43 and <= 0xFB44) or (>= 0xFB46 and <= 0xFBB1) or (>= 0xFBD3 and <= 0xFD3D) or
            (>= 0xFD50 and <= 0xFD8F) or (>= 0xFD92 and <= 0xFDC7) or (>= 0xFDF0 and <= 0xFDFC) or
            (>= 0xFE70 and <= 0xFE74) or (>= 0xFE76 and <= 0xFEFC);
}
