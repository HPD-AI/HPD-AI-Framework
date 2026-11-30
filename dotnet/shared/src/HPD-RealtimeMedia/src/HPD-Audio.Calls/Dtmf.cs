#nullable enable

namespace HPD.Audio.Calls;

/// <summary>A DTMF key. Each value is the key's RFC 4733 event code.</summary>
public enum DtmfDigit
{
    /// <summary>The 0 key.</summary>
    Zero = 0,

    /// <summary>The 1 key.</summary>
    One = 1,

    /// <summary>The 2 key.</summary>
    Two = 2,

    /// <summary>The 3 key.</summary>
    Three = 3,

    /// <summary>The 4 key.</summary>
    Four = 4,

    /// <summary>The 5 key.</summary>
    Five = 5,

    /// <summary>The 6 key.</summary>
    Six = 6,

    /// <summary>The 7 key.</summary>
    Seven = 7,

    /// <summary>The 8 key.</summary>
    Eight = 8,

    /// <summary>The 9 key.</summary>
    Nine = 9,

    /// <summary>The * key.</summary>
    Star = 10,

    /// <summary>The # key.</summary>
    Pound = 11,

    /// <summary>The A key.</summary>
    A = 12,

    /// <summary>The B key.</summary>
    B = 13,

    /// <summary>The C key.</summary>
    C = 14,

    /// <summary>The D key.</summary>
    D = 15
}

/// <summary>Where a received DTMF digit came from.</summary>
public enum DtmfSource
{
    /// <summary>RFC 4733 telephone-event packets in the media stream.</summary>
    Rfc4733,

    /// <summary>The carrier's own signaling, such as a media-stream event from a telephony provider.</summary>
    Carrier,

    /// <summary>Q.23 dual tones in the call's decoded audio, found by <see cref="DtmfToneDetector"/>.</summary>
    InBand,

    /// <summary>A SIP INFO request carrying the digit, as <c>application/dtmf-relay</c> or <c>application/dtmf</c>.</summary>
    SipInfo,

    /// <summary>
    /// A message on the media service's data channel, such as a LiveKit <c>sip_dtmf</c> packet from a phone participant
    /// bridged into a room. The message carries no tone duration.
    /// </summary>
    DataChannel
}

/// <summary>A DTMF digit received on a call.</summary>
/// <param name="Digit">The key.</param>
/// <param name="Source">Where the digit came from.</param>
/// <param name="StartedAt">When the tone started, as the receiver observed it.</param>
/// <param name="Duration">How long the tone lasted, or null when the source does not say.</param>
public readonly record struct DtmfEvent(DtmfDigit Digit, DtmfSource Source, DateTimeOffset StartedAt, TimeSpan? Duration);

/// <summary>Converts between <see cref="DtmfDigit"/> values and the characters on a keypad.</summary>
public static class DtmfDigits
{
    /// <summary>
    /// Parses a keypad character: <c>0</c>-<c>9</c>, <c>*</c>, <c>#</c>, or <c>A</c>-<c>D</c> in
    /// either case.
    /// </summary>
    /// <param name="c">The character.</param>
    /// <param name="digit">The digit, when the character is a keypad character.</param>
    /// <returns>True when <paramref name="c"/> is a keypad character.</returns>
    public static bool TryParse(char c, out DtmfDigit digit)
    {
        switch (c)
        {
            case >= '0' and <= '9':
                digit = (DtmfDigit)(c - '0');
                return true;
            case '*':
                digit = DtmfDigit.Star;
                return true;
            case '#':
                digit = DtmfDigit.Pound;
                return true;
            case >= 'A' and <= 'D':
                digit = (DtmfDigit)(DtmfDigit.A + (c - 'A'));
                return true;
            case >= 'a' and <= 'd':
                digit = (DtmfDigit)(DtmfDigit.A + (c - 'a'));
                return true;
            default:
                digit = default;
                return false;
        }
    }

    /// <summary>Gets the keypad character for a digit; letters are upper case.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="digit"/> is not a defined value.</exception>
    public static char ToChar(DtmfDigit digit) => digit switch
    {
        >= DtmfDigit.Zero and <= DtmfDigit.Nine => (char)('0' + (int)digit),
        DtmfDigit.Star => '*',
        DtmfDigit.Pound => '#',
        >= DtmfDigit.A and <= DtmfDigit.D => (char)('A' + (digit - DtmfDigit.A)),
        _ => throw new ArgumentOutOfRangeException(nameof(digit), digit, "The value is not a DTMF digit.")
    };
}
