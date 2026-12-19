#nullable enable

using System.Globalization;
using System.Text;

namespace HPD.Media.Rtp.Audio.Sdp;

/// <summary>
/// The RFC 4733 event list of a telephone-event fmtp (<c>0-15,66,70-72</c>), as a 256-bit set. Used by
/// the telephone-event answer rule to intersect offered and local events; it is a private copy of the fmtp
/// grammar (RFC 4733 section 7.1.1), so the SDP package needs no RTP payload package.
/// </summary>
internal readonly struct TelephoneEventSet : IEquatable<TelephoneEventSet>
{
    private const int MaxEvent = 255;

    private readonly ulong bits0;
    private readonly ulong bits1;
    private readonly ulong bits2;
    private readonly ulong bits3;

    private TelephoneEventSet(ulong bits0, ulong bits1, ulong bits2, ulong bits3)
    {
        this.bits0 = bits0;
        this.bits1 = bits1;
        this.bits2 = bits2;
        this.bits3 = bits3;
    }

    /// <summary>Gets the DTMF events 0-15, which an absent fmtp means (RFC 4733 section 2.4.1).</summary>
    public static TelephoneEventSet Dtmf => new(0xFFFF, 0, 0, 0);

    public bool IsEmpty => (bits0 | bits1 | bits2 | bits3) == 0;

    /// <summary>
    /// Parses fmtp text. Absent or blank text means 0-15. Malformed items (non-numeric, above 255, or
    /// a reversed range) are skipped; text with no valid item also means 0-15, so a peer's broken fmtp
    /// does not cost it DTMF.
    /// </summary>
    public static TelephoneEventSet Parse(string? fmtp)
    {
        if (string.IsNullOrWhiteSpace(fmtp))
        {
            return Dtmf;
        }

        ulong b0 = 0, b1 = 0, b2 = 0, b3 = 0;
        bool any = false;
        foreach (Range itemRange in fmtp.AsSpan().Split(','))
        {
            ReadOnlySpan<char> item = fmtp.AsSpan(itemRange).Trim();
            int dash = item.IndexOf('-');
            ReadOnlySpan<char> firstText = dash < 0 ? item : item[..dash].TrimEnd();
            ReadOnlySpan<char> lastText = dash < 0 ? item : item[(dash + 1)..].TrimStart();
            if (!TryParseEvent(firstText, out int first) || !TryParseEvent(lastText, out int last) || last < first)
            {
                continue;
            }

            for (int ev = first; ev <= last; ev++)
            {
                ulong bit = 1UL << (ev & 63);
                switch (ev >> 6)
                {
                    case 0: b0 |= bit; break;
                    case 1: b1 |= bit; break;
                    case 2: b2 |= bit; break;
                    default: b3 |= bit; break;
                }
            }

            any = true;
        }

        return any ? new TelephoneEventSet(b0, b1, b2, b3) : Dtmf;
    }

    public bool Contains(int ev)
    {
        if ((uint)ev > MaxEvent)
        {
            return false;
        }

        ulong word = (ev >> 6) switch
        {
            0 => bits0,
            1 => bits1,
            2 => bits2,
            _ => bits3
        };
        return (word & (1UL << (ev & 63))) != 0;
    }

    public TelephoneEventSet Intersect(TelephoneEventSet other)
    {
        return new TelephoneEventSet(bits0 & other.bits0, bits1 & other.bits1, bits2 & other.bits2, bits3 & other.bits3);
    }

    /// <summary>Formats the set as ascending ranges, <c>0-15,66,70-72</c>; an empty set formats as an empty string.</summary>
    public string Format()
    {
        var builder = new StringBuilder();
        int ev = 0;
        while (ev <= MaxEvent)
        {
            if (!Contains(ev))
            {
                ev++;
                continue;
            }

            int last = ev;
            while (last < MaxEvent && Contains(last + 1))
            {
                last++;
            }

            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(ev.ToString(CultureInfo.InvariantCulture));
            if (last > ev)
            {
                builder.Append('-').Append(last.ToString(CultureInfo.InvariantCulture));
            }

            ev = last + 1;
        }

        return builder.ToString();
    }

    public bool Equals(TelephoneEventSet other)
    {
        return bits0 == other.bits0 && bits1 == other.bits1 && bits2 == other.bits2 && bits3 == other.bits3;
    }

    public override bool Equals(object? obj) => obj is TelephoneEventSet other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(bits0, bits1, bits2, bits3);

    private static bool TryParseEvent(ReadOnlySpan<char> text, out int ev)
    {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ev) && ev <= MaxEvent;
    }
}
