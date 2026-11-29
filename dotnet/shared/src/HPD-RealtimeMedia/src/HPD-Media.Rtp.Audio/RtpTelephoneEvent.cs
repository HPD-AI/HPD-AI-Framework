#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Rtp.Audio;

/// <summary>
/// One RFC 4733 telephone-event payload (section 2.3): the event code, the end bit, the volume, and
/// the duration in units of the payload type's RTP clock.
/// </summary>
/// <remarks>
/// <para>
/// The wire form is four bytes: <c>[event][E R volume][duration, big-endian]</c>, with E the top bit
/// of the second byte, R the reserved bit below it, and the volume in the low six bits. The volume
/// is masked with <c>0x3F</c> both when reading and when writing, as pjmedia and libre do
/// (<c>pjmedia/include/pjmedia/rtp.h:187,194</c>, <c>re/src/telev/telev.c:102,125</c>); a mask of
/// <c>0xCF</c> (SIPSorcery <c>net/RTP/RTPEvent.cs:84,104</c>) lets the E bit leak into the volume on
/// read and drops volume bits 4 and 5 on write. R is always sent as 0 and ignored on receive.
/// </para>
/// <para>DTMF digits use event codes 0-15 (RFC 4733 section 3.2): 0-9, <c>*</c> = 10, <c>#</c> = 11, A-D = 12-15.</para>
/// </remarks>
/// <param name="Event">The event code, 0-255.</param>
/// <param name="End">True when the E bit is set: the event has ended and <paramref name="Duration"/> is final.</param>
/// <param name="Volume">The power level of the tone in -dBm0, 0-63 (0 is the loudest).</param>
/// <param name="Duration">The duration of the event (or of the current segment of a long event) in RTP clock units.</param>
public readonly record struct RtpTelephoneEvent(byte Event, bool End, byte Volume, ushort Duration)
{
    /// <summary>The size of the payload in bytes.</summary>
    public const int Size = 4;

    /// <summary>The largest volume the six-bit field carries.</summary>
    public const byte MaxVolume = 0x3F;

    /// <summary>The largest DTMF event code (the D key).</summary>
    public const byte MaxDtmfEvent = 15;

    private const byte EndBit = 0x80;
    private const byte VolumeMask = 0x3F;

    /// <summary>
    /// Reads a telephone-event payload. Bytes after the first four are ignored (a sender may pad);
    /// the reserved bit is ignored.
    /// </summary>
    /// <param name="payload">The RTP payload.</param>
    /// <param name="telephoneEvent">The event when the payload holds at least four bytes.</param>
    /// <returns>True when <paramref name="payload"/> holds at least <see cref="Size"/> bytes.</returns>
    public static bool TryRead(ReadOnlySpan<byte> payload, out RtpTelephoneEvent telephoneEvent)
    {
        if (payload.Length < Size)
        {
            telephoneEvent = default;
            return false;
        }

        byte flags = payload[1];
        telephoneEvent = new RtpTelephoneEvent(
            payload[0],
            (flags & EndBit) != 0,
            (byte)(flags & VolumeMask),
            BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2)));
        return true;
    }

    /// <summary>
    /// Writes the payload: <c>[event][E &lt;&lt; 7 | R = 0 | volume &amp; 0x3F][duration, big-endian]</c>.
    /// </summary>
    /// <param name="destination">At least <see cref="Size"/> bytes.</param>
    /// <returns>
    /// False when <paramref name="destination"/> is shorter than <see cref="Size"/> or
    /// <see cref="Volume"/> is above <see cref="MaxVolume"/>, which the six-bit field cannot carry.
    /// </returns>
    public bool TryWrite(Span<byte> destination)
    {
        if (destination.Length < Size || Volume > MaxVolume)
        {
            return false;
        }

        destination[0] = Event;
        destination[1] = (byte)((End ? EndBit : 0) | (Volume & VolumeMask));
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), Duration);
        return true;
    }
}
