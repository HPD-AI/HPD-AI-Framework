#nullable enable

namespace HPD.Media.Rtp.Audio;

/// <summary>
/// Reads and writes RFC 3389 comfort-noise payloads: one noise-level byte (the level in -dBov,
/// 0-127) followed by zero or more quantized reflection coefficients, one byte each, describing the
/// noise spectrum. A payload with only the level byte is the level-only form, which is also the
/// RFC 3551 static payload type 13 format.
/// </summary>
/// <remarks>
/// <para>
/// dBov is relative to the system's overload point: 0 dBov is a full-scale square wave (RFC 3389
/// section 3; for G.711 mu-law, +-8031, which is +6.18 dBm0). The model order is the number of
/// coefficient bytes. <c>ComfortNoiseGenerator</c> in <c>HPD.Audio.Codecs</c> renders a payload's level
/// and coefficients as audio.
/// </para>
/// <para>The methods are pure and allocation-free.</para>
/// </remarks>
public static class RtpComfortNoisePayload
{
    /// <summary>The largest noise level, in -dBov.</summary>
    public const byte MaxLevel = 127;

    private const byte LevelMask = 0x7F;

    /// <summary>Gets the payload length for a number of reflection coefficients.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="coefficientCount"/> is negative.</exception>
    public static int GetLength(int coefficientCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(coefficientCount);
        return 1 + coefficientCount;
    }

    /// <summary>
    /// Reads a comfort-noise payload. The unused top bit of the level byte, which RFC 3389 says is
    /// always 0, is ignored.
    /// </summary>
    /// <param name="payload">The RTP payload.</param>
    /// <param name="levelMinusDbov">The noise level in -dBov, 0-127.</param>
    /// <param name="reflectionCoefficients">The quantized reflection coefficients, a slice of <paramref name="payload"/>; empty for the level-only form.</param>
    /// <returns>False when the payload is empty.</returns>
    public static bool TryRead(ReadOnlySpan<byte> payload, out byte levelMinusDbov, out ReadOnlySpan<byte> reflectionCoefficients)
    {
        if (payload.IsEmpty)
        {
            levelMinusDbov = 0;
            reflectionCoefficients = default;
            return false;
        }

        levelMinusDbov = (byte)(payload[0] & LevelMask);
        reflectionCoefficients = payload[1..];
        return true;
    }

    /// <summary>Writes a comfort-noise payload.</summary>
    /// <param name="levelMinusDbov">The noise level in -dBov, 0-127.</param>
    /// <param name="reflectionCoefficients">The quantized reflection coefficients; empty for the level-only form.</param>
    /// <param name="destination">At least <see cref="GetLength"/> bytes.</param>
    /// <param name="bytesWritten">The payload length on success.</param>
    /// <returns>False when the level is above 127 or <paramref name="destination"/> is too short.</returns>
    public static bool TryWrite(byte levelMinusDbov, ReadOnlySpan<byte> reflectionCoefficients, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        int length = 1 + reflectionCoefficients.Length;
        if (levelMinusDbov > MaxLevel || destination.Length < length)
        {
            return false;
        }

        destination[0] = levelMinusDbov;
        reflectionCoefficients.CopyTo(destination[1..]);
        bytesWritten = length;
        return true;
    }
}
