#nullable enable

using System.Globalization;
using System.Numerics;

namespace HPD.Media.Rtp.Audio;

/// <summary>
/// A set of RFC 4733 event codes, as a telephone-event <c>a=fmtp</c> lists them (<c>0-15,66,70-72</c>,
/// RFC 4733 section 7.1.1). Stored as a 256-bit map, so it never allocates except to format text.
/// </summary>
/// <remarks>The default value is the empty set. Values are immutable and safe to share between threads.</remarks>
public readonly struct RtpEventSet : IEquatable<RtpEventSet>
{
    /// <summary>The largest event code.</summary>
    public const int MaxEvent = 255;

    // The longest canonical text is every other code: "0,2,4,...,254" (128 numbers, 127 commas, 418 chars).
    private const int MaxFormattedLength = 512;

    private readonly ulong bits0;
    private readonly ulong bits1;
    private readonly ulong bits2;
    private readonly ulong bits3;

    private RtpEventSet(ulong bits0, ulong bits1, ulong bits2, ulong bits3)
    {
        this.bits0 = bits0;
        this.bits1 = bits1;
        this.bits2 = bits2;
        this.bits3 = bits3;
    }

    /// <summary>Gets the empty set.</summary>
    public static RtpEventSet Empty => default;

    /// <summary>Gets the DTMF events 0-15, which an absent fmtp means (RFC 4733 section 2.4.1).</summary>
    public static RtpEventSet Dtmf => new(0xFFFF, 0, 0, 0);

    /// <summary>Gets a value indicating whether the set has no events.</summary>
    public bool IsEmpty => (bits0 | bits1 | bits2 | bits3) == 0;

    /// <summary>Gets the number of events in the set.</summary>
    public int Count =>
        BitOperations.PopCount(bits0) + BitOperations.PopCount(bits1) + BitOperations.PopCount(bits2) + BitOperations.PopCount(bits3);

    /// <summary>Creates the set of the events <paramref name="first"/> through <paramref name="last"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">An end is outside 0-255, or <paramref name="last"/> is below <paramref name="first"/>.</exception>
    public static RtpEventSet Range(int first, int last)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(last, MaxEvent);
        ArgumentOutOfRangeException.ThrowIfLessThan(last, first);
        return default(RtpEventSet).WithRange(first, last);
    }

    /// <summary>
    /// Parses the event list of a telephone-event fmtp. Empty or blank text (no fmtp) means
    /// <see cref="Dtmf"/> (RFC 4733 section 2.4.1). Items are separated by commas; each is a code or
    /// an ascending range <c>first-last</c> of codes 0-255. Whitespace around items and around the dash
    /// is tolerated; overlapping and repeated items are merged.
    /// </summary>
    /// <param name="fmtp">The fmtp value, for example <c>0-15,66,70-72</c>.</param>
    /// <param name="set">The parsed set on success; empty on failure.</param>
    /// <returns>
    /// False when any item is empty, not a number, above 255, or a descending range. A caller that
    /// wants to keep DTMF working despite a peer's malformed fmtp falls back to <see cref="Dtmf"/>.
    /// </returns>
    public static bool TryParse(ReadOnlySpan<char> fmtp, out RtpEventSet set)
    {
        set = default;
        ReadOnlySpan<char> text = fmtp.Trim();
        if (text.IsEmpty)
        {
            set = Dtmf;
            return true;
        }

        RtpEventSet result = default;
        while (true)
        {
            int comma = text.IndexOf(',');
            ReadOnlySpan<char> item = (comma < 0 ? text : text[..comma]).Trim();
            int dash = item.IndexOf('-');
            ReadOnlySpan<char> firstText = dash < 0 ? item : item[..dash].TrimEnd();
            ReadOnlySpan<char> lastText = dash < 0 ? item : item[(dash + 1)..].TrimStart();
            if (!TryParseEvent(firstText, out int first) || !TryParseEvent(lastText, out int last) || last < first)
            {
                return false;
            }

            result = result.WithRange(first, last);
            if (comma < 0)
            {
                break;
            }

            text = text[(comma + 1)..];
        }

        set = result;
        return true;
    }

    /// <summary>Gets a value indicating whether <paramref name="ev"/> is in the set; false for values outside 0-255.</summary>
    public bool Contains(int ev)
    {
        if ((uint)ev > MaxEvent)
        {
            return false;
        }

        return (Word(ev >> 6) & (1UL << (ev & 63))) != 0;
    }

    /// <summary>Returns the events in both sets (the answer's fmtp, RFC 4733 section 7.1.1).</summary>
    public RtpEventSet Intersect(RtpEventSet other) =>
        new(bits0 & other.bits0, bits1 & other.bits1, bits2 & other.bits2, bits3 & other.bits3);

    /// <summary>Returns the events in either set.</summary>
    public RtpEventSet Union(RtpEventSet other) =>
        new(bits0 | other.bits0, bits1 | other.bits1, bits2 | other.bits2, bits3 | other.bits3);

    /// <summary>
    /// Formats the set as an fmtp event list in canonical form: ascending, runs of two or more as
    /// <c>first-last</c>, for example <c>0-15,66,70-72</c>. The empty set formats as an empty string.
    /// </summary>
    public string Format()
    {
        Span<char> buffer = stackalloc char[MaxFormattedLength];
        _ = TryFormat(buffer, out int written);
        return written == 0 ? string.Empty : new string(buffer[..written]);
    }

    /// <summary>Formats the set as <see cref="Format"/> does, into caller storage, without allocating.</summary>
    /// <param name="destination">The characters.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <returns>False when <paramref name="destination"/> is too short; nothing useful is written then.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;
        int position = 0;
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

            if (position > 0)
            {
                if (position >= destination.Length)
                {
                    return false;
                }

                destination[position++] = ',';
            }

            if (!ev.TryFormat(destination[position..], out int digits, provider: CultureInfo.InvariantCulture))
            {
                return false;
            }

            position += digits;
            if (last > ev)
            {
                if (position >= destination.Length)
                {
                    return false;
                }

                destination[position++] = '-';
                if (!last.TryFormat(destination[position..], out digits, provider: CultureInfo.InvariantCulture))
                {
                    return false;
                }

                position += digits;
            }

            ev = last + 1;
        }

        charsWritten = position;
        return true;
    }

    /// <inheritdoc />
    public bool Equals(RtpEventSet other) =>
        bits0 == other.bits0 && bits1 == other.bits1 && bits2 == other.bits2 && bits3 == other.bits3;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RtpEventSet other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(bits0, bits1, bits2, bits3);

    /// <summary>Returns <see cref="Format"/>.</summary>
    public override string ToString() => Format();

    /// <summary>Compares two sets for equality.</summary>
    public static bool operator ==(RtpEventSet left, RtpEventSet right) => left.Equals(right);

    /// <summary>Compares two sets for inequality.</summary>
    public static bool operator !=(RtpEventSet left, RtpEventSet right) => !left.Equals(right);

    private ulong Word(int index) => index switch
    {
        0 => bits0,
        1 => bits1,
        2 => bits2,
        _ => bits3
    };

    private RtpEventSet WithRange(int first, int last)
    {
        ulong b0 = bits0, b1 = bits1, b2 = bits2, b3 = bits3;
        for (int word = first >> 6; word <= last >> 6; word++)
        {
            int low = Math.Max(first, word * 64) - (word * 64);
            int high = Math.Min(last, (word * 64) + 63) - (word * 64);
            ulong mask = (high == 63 ? ulong.MaxValue : (1UL << (high + 1)) - 1) & ~((1UL << low) - 1);
            switch (word)
            {
                case 0: b0 |= mask; break;
                case 1: b1 |= mask; break;
                case 2: b2 |= mask; break;
                default: b3 |= mask; break;
            }
        }

        return new RtpEventSet(b0, b1, b2, b3);
    }

    private static bool TryParseEvent(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        if (text.IsEmpty || text.Length > 3)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            value = (value * 10) + (c - '0');
        }

        return value <= MaxEvent;
    }
}
