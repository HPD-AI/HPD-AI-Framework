#nullable enable

using System.Buffers;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// Which characters a URI component carries literally; every other character is written as <c>%HH</c> of its UTF-8 octets
/// (RFC 3261 sections 19.1.2 and 25.1).
/// </summary>
internal enum SipEscapeSet
{
    /// <summary>user: unreserved / user-unreserved.</summary>
    User,

    /// <summary>password: unreserved / "&amp;" / "=" / "+" / "$" / ",".</summary>
    Password,

    /// <summary>pname, pvalue: unreserved / param-unreserved.</summary>
    Parameter,

    /// <summary>hname, hvalue: unreserved / hnv-unreserved.</summary>
    Header
}

/// <summary>
/// <c>%HH</c> escaping for SIP URI components (RFC 3261 section 19.1.2). Hosts are never escaped or decoded; display names
/// and other header text are not URIs, so <c>%</c> there is literal (RFC 4475 section 3.1.1.5).
/// </summary>
internal static class SipEscaping
{
    private const string HexDigits = "0123456789ABCDEF";

    /// <summary>
    /// Checks that every <c>%</c> in <paramref name="text"/> starts a valid <c>%HH</c> escape and every other char is allowed
    /// by <paramref name="isAllowed"/>.
    /// </summary>
    public static bool IsValidEscaped(ReadOnlySpan<char> text, Func<char, bool> isAllowed)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '%')
            {
                if (i + 2 >= text.Length || !SipTextScanner.IsHex(text[i + 1]) || !SipTextScanner.IsHex(text[i + 2]))
                {
                    return false;
                }

                i += 2;
                continue;
            }

            if (!isAllowed(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Decodes the <c>%HH</c> escapes of <paramref name="text"/>; the octets are read as UTF-8 (invalid sequences become
    /// U+FFFD). Returns false when an escape is malformed.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<char> text, out string decoded)
    {
        if (text.IndexOf('%') < 0)
        {
            decoded = text.ToString();
            return true;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = null;
        Span<byte> bytes = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            int written = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '%')
                {
                    if (i + 2 >= text.Length || !TryHex(text[i + 1], out int high) || !TryHex(text[i + 2], out int low))
                    {
                        decoded = string.Empty;
                        return false;
                    }

                    bytes[written++] = (byte)((high << 4) | low);
                    i += 2;
                }
                else if (c < 0x80)
                {
                    bytes[written++] = (byte)c;
                }
                else
                {
                    int length = char.IsHighSurrogate(c) && i + 1 < text.Length ? 2 : 1;
                    written += Encoding.UTF8.GetBytes(text.Slice(i, length), bytes[written..]);
                    i += length - 1;
                }
            }

            decoded = Encoding.UTF8.GetString(bytes[..written]);
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Decodes <paramref name="text"/> or throws <see cref="FormatException"/> for a malformed escape.</summary>
    public static string Decode(ReadOnlySpan<char> text) =>
        TryDecode(text, out string decoded) ? decoded : throw new FormatException("Malformed %-escape.");

    /// <summary>Escapes every char of <paramref name="value"/> that <paramref name="set"/> does not carry literally.</summary>
    public static string Encode(string value, SipEscapeSet set)
    {
        bool needs = false;
        foreach (char c in value)
        {
            if (!IsLiteral(c, set))
            {
                needs = true;
                break;
            }
        }

        if (!needs)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 8);
        Span<byte> utf8 = stackalloc byte[4];
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (IsLiteral(c, set))
            {
                builder.Append(c);
                continue;
            }

            int length = char.IsHighSurrogate(c) && i + 1 < value.Length ? 2 : 1;
            int count = Encoding.UTF8.GetBytes(value.AsSpan(i, length), utf8);
            for (int b = 0; b < count; b++)
            {
                builder.Append('%').Append(HexDigits[utf8[b] >> 4]).Append(HexDigits[utf8[b] & 0xF]);
            }

            i += length - 1;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Produces the comparison form of escaped URI userinfo (RFC 3261 section 19.1.4): escapes of characters outside the
    /// RFC 2396 reserved set become the character, escapes of reserved and non-ASCII octets stay as upper-case <c>%HH</c>,
    /// and literal characters are kept as written (userinfo comparison is case-sensitive).
    /// </summary>
    public static string CanonicalizeUserInfo(ReadOnlySpan<char> escaped)
    {
        if (escaped.IndexOf('%') < 0)
        {
            return escaped.ToString();
        }

        var builder = new StringBuilder(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            char c = escaped[i];
            if (c == '%' && i + 2 < escaped.Length && TryHex(escaped[i + 1], out int high) && TryHex(escaped[i + 2], out int low))
            {
                int octet = (high << 4) | low;
                if (octet < 0x80 && !IsReserved((char)octet))
                {
                    builder.Append((char)octet);
                }
                else
                {
                    builder.Append('%').Append(HexDigits[high]).Append(HexDigits[low]);
                }

                i += 2;
                continue;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Gets whether <paramref name="c"/> is in the RFC 2396 reserved set: ; / ? : @ &amp; = + $ ,.</summary>
    public static bool IsReserved(char c) => c is ';' or '/' or '?' or ':' or '@' or '&' or '=' or '+' or '$' or ',';

    private static bool IsLiteral(char c, SipEscapeSet set) => set switch
    {
        SipEscapeSet.User => SipTextScanner.IsUserChar(c),
        SipEscapeSet.Password => SipTextScanner.IsPasswordChar(c),
        SipEscapeSet.Parameter => SipTextScanner.IsParamChar(c),
        _ => SipTextScanner.IsHeaderChar(c)
    };

    private static bool TryHex(char c, out int value)
    {
        if (SipTextScanner.IsDigit(c))
        {
            value = c - '0';
            return true;
        }

        int lower = c | 0x20;
        if (lower is >= 'a' and <= 'f')
        {
            value = lower - 'a' + 10;
            return true;
        }

        value = 0;
        return false;
    }
}
