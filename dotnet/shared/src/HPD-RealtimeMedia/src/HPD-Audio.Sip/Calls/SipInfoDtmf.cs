#nullable enable

using System.Globalization;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// Reads DTMF digits from SIP INFO bodies (design section 7.3): <c>application/dtmf-relay</c> (<c>Signal=5</c> and
/// <c>Duration=160</c> lines, the form Cisco introduced and Asterisk, FreeSWITCH, and Telnyx send) and <c>application/dtmf</c>
/// (the bare key, or its RFC 4733 event code).
/// </summary>
internal static class SipInfoDtmf
{
    /// <summary>The DTMF body types, for an <c>Accept</c> header.</summary>
    public const string AcceptedTypes = "application/dtmf-relay, application/dtmf";

    /// <summary>Gets whether a content type is one of the DTMF types.</summary>
    public static bool IsDtmfType(SipMediaType? type, out bool relay)
    {
        relay = false;
        if (type is null || !type.Type.Equals("application", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (type.Subtype.Equals("dtmf-relay", StringComparison.OrdinalIgnoreCase))
        {
            relay = true;
            return true;
        }

        return type.Subtype.Equals("dtmf", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parses a DTMF INFO body.</summary>
    /// <param name="body">The body text.</param>
    /// <param name="relay">True for <c>application/dtmf-relay</c>, false for <c>application/dtmf</c>.</param>
    /// <param name="digit">The digit.</param>
    /// <param name="duration">The duration the body states, or null.</param>
    /// <returns>False when the body names no DTMF key (a flash hook, event 16, is not a key).</returns>
    public static bool TryParse(ReadOnlySpan<char> body, bool relay, out DtmfDigit digit, out TimeSpan? duration)
    {
        digit = default;
        duration = null;
        bool found = false;
        foreach (Range range in body.Split('\n'))
        {
            ReadOnlySpan<char> line = body[range].Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals < 0)
            {
                // application/dtmf: the key itself (or its event code) as the whole body.
                if (!relay && !found && TryParseKey(line, out digit))
                {
                    found = true;
                }

                continue;
            }

            ReadOnlySpan<char> name = line[..equals].Trim();
            ReadOnlySpan<char> value = line[(equals + 1)..].Trim();
            if (name.Equals("Signal", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseKey(value, out digit))
                {
                    return false;
                }

                found = true;
            }
            else if (name.Equals("Duration", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds) && milliseconds is > 0 and <= 60_000)
            {
                duration = TimeSpan.FromMilliseconds(milliseconds);
            }
        }

        return found;
    }

    // A keypad character, or an RFC 4733 event code 0-15 (10 is *, 11 is #).
    private static bool TryParseKey(ReadOnlySpan<char> text, out DtmfDigit digit)
    {
        digit = default;
        if (text.Length == 1 && DtmfDigits.TryParse(text[0], out digit))
        {
            return true;
        }

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int code) && code is >= 0 and <= 15)
        {
            digit = (DtmfDigit)code;
            return true;
        }

        return false;
    }
}

/// <summary>
/// Delivers a key press once when the peer sends it both as a SIP INFO and as an RFC 4733 event (design section 7.3): the
/// first to arrive is delivered, and the other for the same digit within 150 ms of it is dropped. An RFC 4733 event spans
/// its key press (start to start + duration) and is reported at its end; an INFO marks the press when it arrives. Thread
/// safe: INFO arrives on the session's executor, RFC 4733 events on the media loop.
/// </summary>
internal sealed class SipDtmfDeduplicator(TimeProvider time)
{
    /// <summary>How close two reports of the same digit must be to count as one key press.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan Retention = TimeSpan.FromSeconds(10);
    private readonly object gate = new();
    private readonly List<Press> recent = [];

    /// <summary>Records an RFC 4733 event; false when an INFO already delivered this key press.</summary>
    public bool AcceptRfc4733(DtmfDigit digit, DateTimeOffset startedAt, TimeSpan? duration) =>
        Accept(new Press(digit, Info: false, startedAt, startedAt + (duration ?? TimeSpan.Zero)));

    /// <summary>Records an INFO digit arriving now; false when an RFC 4733 event already delivered this key press.</summary>
    public bool AcceptInfo(DtmfDigit digit, TimeSpan? duration)
    {
        DateTimeOffset now = time.GetUtcNow();
        return Accept(new Press(digit, Info: true, now, now + (duration ?? TimeSpan.Zero)));
    }

    private bool Accept(Press press)
    {
        lock (gate)
        {
            DateTimeOffset horizon = press.Start - Retention;
            recent.RemoveAll(old => old.End < horizon);
            for (int i = 0; i < recent.Count; i++)
            {
                Press other = recent[i];
                if (other.Info != press.Info && !other.Matched && other.Digit == press.Digit &&
                    press.Start <= other.End + Window && other.Start <= press.End + Window)
                {
                    recent[i] = other with { Matched = true };
                    return false;
                }
            }

            recent.Add(press);
            return true;
        }
    }

    private readonly record struct Press(DtmfDigit Digit, bool Info, DateTimeOffset Start, DateTimeOffset End, bool Matched = false);
}
