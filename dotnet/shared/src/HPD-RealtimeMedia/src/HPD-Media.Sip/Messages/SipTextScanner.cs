#nullable enable

using System.Runtime.CompilerServices;

namespace HPD.Media.Sip;

/// <summary>
/// A start and length inside a span of text, used to describe a parsed element without allocating a string.
/// </summary>
internal readonly record struct SipTextRange(int Start, int Length)
{
    /// <summary>Gets a range that marks an absent element.</summary>
    public static SipTextRange None => new(-1, 0);

    /// <summary>Gets whether the element is present (it may still be empty).</summary>
    public bool IsPresent => Start >= 0;

    /// <summary>Gets the exclusive end offset.</summary>
    public int End => Start + Length;

    /// <summary>Returns the range shifted by <paramref name="offset"/>, or <see cref="None"/> when absent.</summary>
    public SipTextRange Offset(int offset) => IsPresent ? new SipTextRange(Start + offset, Length) : this;

    /// <summary>Returns the slice of <paramref name="text"/> this range describes; empty when absent.</summary>
    public ReadOnlySpan<char> Slice(ReadOnlySpan<char> text) => IsPresent ? text.Slice(Start, Length) : default;

    /// <summary>Returns the slice of <paramref name="bytes"/> this range describes; empty when absent.</summary>
    public ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> bytes) => IsPresent ? bytes.Slice(Start, Length) : default;
}

/// <summary>
/// Character classes of the RFC 3261 section 25.1 grammar and a cursor over header text. The text it reads is either
/// a header value already unfolded to single-line form, or a Latin-1 view of received bytes, where every byte maps to
/// one char so offsets equal byte offsets and UTF-8 octets appear as chars from U+0080 to U+00FF.
/// </summary>
internal ref struct SipTextScanner
{
    private const ushort Alnum = 1 << 0;
    private const ushort Mark = 1 << 1;            // - _ . ! ~ * ' ( )
    private const ushort Token = 1 << 2;           // alphanum - . ! % * _ + ` ' ~
    private const ushort Word = 1 << 3;            // token + ( ) < > : \ " / [ ] ? { }
    private const ushort UserUnreserved = 1 << 4;  // & = + $ , ; ? /
    private const ushort PasswordExtra = 1 << 5;   // & = + $ ,
    private const ushort ParamUnreserved = 1 << 6; // [ ] / : & + $
    private const ushort HnvUnreserved = 1 << 7;   // [ ] / ? : + $
    private const ushort Hex = 1 << 8;
    private const ushort HostChar = 1 << 9;        // alphanum - . _ (pjsip HOST, sip_parser.c:48)
    private const ushort SchemeChar = 1 << 10;     // alphanum + - .

    private static readonly ushort[] Classes = BuildClasses();

    private readonly ReadOnlySpan<char> text;
    private int position;

    /// <summary>Creates a scanner positioned at the start of <paramref name="text"/>.</summary>
    public SipTextScanner(ReadOnlySpan<char> text)
    {
        this.text = text;
        position = 0;
    }

    /// <summary>Gets the text being scanned.</summary>
    public readonly ReadOnlySpan<char> Text => text;

    /// <summary>Gets or sets the current offset.</summary>
    public int Position
    {
        readonly get => position;
        set => position = value;
    }

    /// <summary>Gets whether the cursor is at the end of the text.</summary>
    public readonly bool AtEnd => position >= text.Length;

    /// <summary>Gets the character at the cursor, or <c>'\0'</c> at the end.</summary>
    public readonly char Current => position < text.Length ? text[position] : '\0';

    /// <summary>Gets the text from the cursor to the end.</summary>
    public readonly ReadOnlySpan<char> Remaining => text[position..];

    /// <summary>Skips spaces and horizontal tabs (LWS in unfolded text). Returns whether any were skipped.</summary>
    public bool SkipLws()
    {
        int start = position;
        while (position < text.Length && IsLws(text[position]))
        {
            position++;
        }

        return position > start;
    }

    /// <summary>Consumes <paramref name="c"/> when it is at the cursor.</summary>
    public bool TryConsume(char c)
    {
        if (position < text.Length && text[position] == c)
        {
            position++;
            return true;
        }

        return false;
    }

    /// <summary>Consumes optional LWS, <paramref name="c"/>, and optional LWS (the SWS-wrapped separators of RFC 3261 25.1).</summary>
    public bool TryConsumeSeparator(char c)
    {
        int start = position;
        SkipLws();
        if (TryConsume(c))
        {
            SkipLws();
            return true;
        }

        position = start;
        return false;
    }

    /// <summary>Reads a token (RFC 3261 25.1). Returns false, without moving, when no token char is at the cursor.</summary>
    public bool TryReadToken(out SipTextRange range)
    {
        int start = position;
        while (position < text.Length && IsTokenChar(text[position]))
        {
            position++;
        }

        range = new SipTextRange(start, position - start);
        return range.Length > 0;
    }

    /// <summary>
    /// Reads a quoted string (RFC 3261 25.1) including its quotes. Returns false, restoring the cursor, when the string
    /// is not terminated or holds a raw control character.
    /// </summary>
    public bool TryReadQuotedString(out SipTextRange range)
    {
        int start = position;
        range = default;
        if (!TryConsume('"'))
        {
            return false;
        }

        while (position < text.Length)
        {
            char c = text[position];
            if (c == '"')
            {
                position++;
                range = new SipTextRange(start, position - start);
                return true;
            }

            if (c == '\\')
            {
                // quoted-pair = "\" (%x00-09 / %x0B-0C / %x0E-7F)
                if (position + 1 >= text.Length)
                {
                    break;
                }

                char next = text[position + 1];
                if (next == '\n' || next == '\r' || next > 0x7F)
                {
                    break;
                }

                position += 2;
                continue;
            }

            if (c < 0x20 && c != '\t')
            {
                break;
            }

            if (c == 0x7F)
            {
                break;
            }

            position++;
        }

        position = start;
        return false;
    }

    /// <summary>Gets whether <paramref name="c"/> is SP or HTAB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsLws(char c) => c == ' ' || c == '\t';

    /// <summary>Gets whether <paramref name="c"/> is a token char.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsTokenChar(char c) => Has(c, Token);

    /// <summary>Gets whether <paramref name="c"/> is a word char (Call-ID, RFC 3261 25.1).</summary>
    public static bool IsWordChar(char c) => Has(c, Word);

    /// <summary>Gets whether <paramref name="c"/> is alphanumeric ASCII.</summary>
    public static bool IsAlnum(char c) => Has(c, Alnum);

    /// <summary>Gets whether <paramref name="c"/> is an unreserved char (alphanum / mark).</summary>
    public static bool IsUnreserved(char c) => Has(c, (ushort)(Alnum | Mark));

    /// <summary>Gets whether <paramref name="c"/> may appear literally in a URI user part (escapes aside).</summary>
    public static bool IsUserChar(char c) => Has(c, (ushort)(Alnum | Mark | UserUnreserved));

    /// <summary>Gets whether <paramref name="c"/> may appear literally in a URI password (escapes aside).</summary>
    public static bool IsPasswordChar(char c) => Has(c, (ushort)(Alnum | Mark | PasswordExtra));

    /// <summary>Gets whether <paramref name="c"/> may appear literally in a URI parameter name or value (escapes aside).</summary>
    public static bool IsParamChar(char c) => Has(c, (ushort)(Alnum | Mark | ParamUnreserved));

    /// <summary>Gets whether <paramref name="c"/> may appear literally in a URI header name or value (escapes aside).</summary>
    public static bool IsHeaderChar(char c) => Has(c, (ushort)(Alnum | Mark | HnvUnreserved));

    /// <summary>Gets whether <paramref name="c"/> may appear in a host name (alphanum, '-', '.', and the tolerated '_').</summary>
    public static bool IsHostChar(char c) => Has(c, HostChar);

    /// <summary>Gets whether <paramref name="c"/> may appear in a URI scheme after its first letter.</summary>
    public static bool IsSchemeChar(char c) => Has(c, SchemeChar);

    /// <summary>Gets whether <paramref name="c"/> is a hexadecimal digit.</summary>
    public static bool IsHex(char c) => Has(c, Hex);

    /// <summary>Gets whether <paramref name="c"/> is an ASCII digit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsDigit(char c) => (uint)(c - '0') <= 9;

    /// <summary>Gets whether <paramref name="c"/> is an ASCII letter.</summary>
    public static bool IsAlpha(char c) => (uint)((c | 0x20) - 'a') <= 'z' - 'a';

    /// <summary>Gets whether every char of <paramref name="text"/> is a token char and it is not empty.</summary>
    public static bool IsToken(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!IsTokenChar(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns <paramref name="text"/> without leading and trailing SP/HTAB.</summary>
    public static ReadOnlySpan<char> TrimLws(ReadOnlySpan<char> text)
    {
        int start = 0;
        int end = text.Length;
        while (start < end && IsLws(text[start]))
        {
            start++;
        }

        while (end > start && IsLws(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    /// <summary>Returns the range of <paramref name="text"/> without leading and trailing SP/HTAB, relative to <paramref name="text"/>.</summary>
    public static SipTextRange TrimLwsRange(ReadOnlySpan<char> text)
    {
        int start = 0;
        int end = text.Length;
        while (start < end && IsLws(text[start]))
        {
            start++;
        }

        while (end > start && IsLws(text[end - 1]))
        {
            end--;
        }

        return new SipTextRange(start, end - start);
    }

    /// <summary>
    /// Parses a decimal number of at most <paramref name="max"/>. Leading zeros are allowed (RFC 4475 3.1.1.1); signs,
    /// empty input, and overflow are rejected.
    /// </summary>
    public static bool TryParseDecimal(ReadOnlySpan<char> text, ulong max, out ulong value)
    {
        value = 0;
        if (text.IsEmpty)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!IsDigit(c))
            {
                return false;
            }

            ulong digit = (ulong)(c - '0');
            if (value > (max - digit) / 10)
            {
                return false;
            }

            value = (value * 10) + digit;
        }

        return true;
    }

    /// <summary>Parses a 32-bit unsigned decimal (RFC 3261 delta-seconds, CSeq numbers).</summary>
    public static bool TryParseUInt32(ReadOnlySpan<char> text, out uint value)
    {
        bool ok = TryParseDecimal(text, uint.MaxValue, out ulong result);
        value = (uint)result;
        return ok;
    }

    /// <summary>Compares two spans ASCII case-insensitively.</summary>
    public static bool EqualsIgnoreCase(ReadOnlySpan<char> a, ReadOnlySpan<char> b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the next comma at nesting level zero: outside quoted strings and outside <c>&lt;...&gt;</c>. Returns -1 when
    /// there is none.
    /// </summary>
    public static int IndexOfTopLevelComma(ReadOnlySpan<char> text)
    {
        bool quoted = false;
        int angle = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case '<':
                    angle++;
                    break;
                case '>':
                    if (angle > 0)
                    {
                        angle--;
                    }

                    break;
                case ',' when angle == 0:
                    return i;
            }
        }

        return -1;
    }

    /// <summary>Removes the surrounding quotes of a quoted string and resolves its quoted-pairs.</summary>
    public static string Unquote(ReadOnlySpan<char> quoted)
    {
        if (quoted.Length < 2 || quoted[0] != '"' || quoted[^1] != '"')
        {
            return quoted.ToString();
        }

        ReadOnlySpan<char> inner = quoted[1..^1];
        if (inner.IndexOf('\\') < 0)
        {
            return inner.ToString();
        }

        return string.Create(CountUnquoted(inner), inner.ToString(), static (destination, source) =>
        {
            int written = 0;
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                if (c == '\\' && i + 1 < source.Length)
                {
                    c = source[++i];
                }

                destination[written++] = c;
            }
        });
    }

    /// <summary>Quotes <paramref name="value"/> as a quoted string, escaping <c>"</c> and <c>\</c>.</summary>
    public static string Quote(string value)
    {
        int extra = 0;
        foreach (char c in value)
        {
            if (c == '"' || c == '\\')
            {
                extra++;
            }
        }

        return string.Create(value.Length + extra + 2, value, static (destination, source) =>
        {
            int written = 0;
            destination[written++] = '"';
            foreach (char c in source)
            {
                if (c == '"' || c == '\\')
                {
                    destination[written++] = '\\';
                }

                destination[written++] = c;
            }

            destination[written] = '"';
        });
    }

    private static int CountUnquoted(ReadOnlySpan<char> inner)
    {
        int count = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length)
            {
                i++;
            }

            count++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Has(char c, ushort flags) => c < 128 && (Classes[c] & flags) != 0;

    private static ushort[] BuildClasses()
    {
        var classes = new ushort[128];
        for (char c = '0'; c <= '9'; c++)
        {
            classes[c] |= Alnum | Token | Word | Hex | HostChar | SchemeChar;
        }

        for (char c = 'a'; c <= 'z'; c++)
        {
            classes[c] |= Alnum | Token | Word | HostChar | SchemeChar;
            classes[char.ToUpperInvariant(c)] |= Alnum | Token | Word | HostChar | SchemeChar;
        }

        for (char c = 'a'; c <= 'f'; c++)
        {
            classes[c] |= Hex;
            classes[char.ToUpperInvariant(c)] |= Hex;
        }

        Add(classes, "-_.!~*'()", Mark);
        Add(classes, "-.!%*_+`'~", Token);
        Add(classes, "-.!%*_+`'~()<>:\\\"/[]?{}", Word);
        Add(classes, "&=+$,;?/", UserUnreserved);
        Add(classes, "&=+$,", PasswordExtra);
        Add(classes, "[]/:&+$", ParamUnreserved);
        Add(classes, "[]/?:+$", HnvUnreserved);
        Add(classes, "-._", HostChar);
        Add(classes, "+-.", SchemeChar);
        return classes;
    }

    private static void Add(ushort[] classes, string chars, ushort flag)
    {
        foreach (char c in chars)
        {
            classes[c] |= flag;
        }
    }
}
