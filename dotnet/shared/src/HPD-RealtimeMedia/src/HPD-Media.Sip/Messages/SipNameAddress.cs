#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// A name-addr or addr-spec with header parameters (RFC 3261 section 20.10): the value of From, To, Contact, Route,
/// Record-Route, Refer-To, P-Asserted-Identity, and similar headers. In addr-spec form (no angle brackets) parameters after
/// the URI belong to the header, not the URI (RFC 3261 section 20).
/// </summary>
public sealed class SipNameAddress
{
    /// <summary>Creates a name-addr.</summary>
    /// <param name="uri">The URI.</param>
    /// <param name="displayName">The display name, unquoted, or null.</param>
    /// <param name="parameters">Header parameters such as <c>tag</c>, or null.</param>
    public SipNameAddress(SipUri uri, string? displayName = null, SipParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(uri);
        Uri = uri;
        DisplayName = displayName;
        Parameters = parameters ?? SipParameters.Empty;
    }

    /// <summary>Gets the display name with quotes removed and quoted-pairs resolved, or null.</summary>
    public string? DisplayName { get; }

    /// <summary>Gets the URI.</summary>
    public SipUri Uri { get; }

    /// <summary>Gets the header parameters, values as written.</summary>
    public SipParameters Parameters { get; }

    /// <summary>Gets the <c>tag</c> parameter (RFC 3261 section 19.3), or null.</summary>
    public string? Tag => Parameters["tag"];

    /// <summary>
    /// Parses a name-addr or addr-spec with parameters. Leading and trailing whitespace is ignored; inside the value the
    /// RFC 3261 grammar applies, with whitespace inside angle brackets and UTF-8 in an unquoted display name tolerated.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipNameAddress? value) =>
        TryParse(text, strict: false, SipParameterSyntax.DefaultMaxParameters, out value);

    /// <summary>Parses a name-addr or addr-spec with parameters, or throws <see cref="FormatException"/>.</summary>
    public static SipNameAddress Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out SipNameAddress? value) ? value : throw new FormatException($"'{text}' is not a valid name-addr.");
    }

    /// <summary>Returns a copy with the <c>tag</c> parameter set.</summary>
    public SipNameAddress WithTag(string tag)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        return new SipNameAddress(Uri, DisplayName, Parameters.With("tag", tag));
    }

    /// <summary>Returns a copy with a header parameter set (null makes it a flag).</summary>
    public SipNameAddress WithParameter(string name, string? value) => new(Uri, DisplayName, Parameters.With(name, value));

    /// <summary>Returns a copy with the URI replaced.</summary>
    public SipNameAddress WithUri(SipUri uri) => new(uri, DisplayName, Parameters);

    /// <summary>Returns the value in name-addr form: <c>"Display Name" &lt;uri&gt;;params</c>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder(64);
        if (DisplayName is not null)
        {
            builder.Append(SipTextScanner.Quote(DisplayName)).Append(' ');
        }

        builder.Append('<').Append(Uri.ToString()).Append('>');
        Parameters.AppendHeaderForm(builder);
        return builder.ToString();
    }

    internal static bool TryParse(ReadOnlySpan<char> text, bool strict, int maxParameters, [NotNullWhen(true)] out SipNameAddress? value)
    {
        value = null;
        var parameters = new List<SipParameter>();
        if (!SipNameAddressSyntax.TryScan(text, strict, maxParameters, parameters, out SipNameAddressRanges ranges, out _))
        {
            return false;
        }

        SipUri? uri = SipUri.FromRanges(ranges.Uri.Slice(text), ranges.UriRanges, null);
        if (uri is null)
        {
            return false;
        }

        string? displayName = null;
        if (ranges.DisplayName.IsPresent)
        {
            ReadOnlySpan<char> display = ranges.DisplayName.Slice(text);
            displayName = ranges.DisplayNameQuoted ? SipTextScanner.Unquote(display) : display.ToString();
        }

        value = new SipNameAddress(uri, displayName, SipParameters.FromList(parameters));
        return true;
    }
}

/// <summary>
/// One Contact value (RFC 3261 section 20.10): an address with <c>expires</c> and <c>q</c>, or the wildcard <c>*</c> of a
/// REGISTER that removes every binding.
/// </summary>
public sealed class SipContact
{
    private SipContact(SipNameAddress? address, uint? expires, double? q)
    {
        Address = address;
        Expires = expires;
        Q = q;
    }

    /// <summary>Creates a contact for <paramref name="address"/>; <c>expires</c> and <c>q</c> are read from its parameters.</summary>
    /// <exception cref="ArgumentException">The <c>expires</c> or <c>q</c> parameter is malformed.</exception>
    public SipContact(SipNameAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!TryReadParameters(address.Parameters, out uint? expires, out double? q))
        {
            throw new ArgumentException("The expires or q parameter is malformed.", nameof(address));
        }

        Address = address;
        Expires = expires;
        Q = q;
    }

    /// <summary>Gets the wildcard contact <c>*</c>.</summary>
    public static SipContact Wildcard { get; } = new(null, null, null);

    /// <summary>Gets whether this is the wildcard <c>*</c>.</summary>
    [MemberNotNullWhen(false, nameof(Address))]
    public bool IsWildcard => Address is null;

    /// <summary>Gets the address, or null for the wildcard.</summary>
    public SipNameAddress? Address { get; }

    /// <summary>Gets the <c>expires</c> parameter in seconds, or null when absent.</summary>
    public uint? Expires { get; }

    /// <summary>Gets the <c>q</c> parameter (0 to 1), or null when absent.</summary>
    public double? Q { get; }

    /// <summary>
    /// Parses one Contact value. Fails when the address is malformed, or when <c>expires</c> is not a 32-bit number or
    /// <c>q</c> is not a qvalue (RFC 4475 section 3.1.2.4).
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipContact? contact)
    {
        contact = null;
        ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(text);
        if (trimmed.Length == 1 && trimmed[0] == '*')
        {
            contact = Wildcard;
            return true;
        }

        if (!SipNameAddress.TryParse(trimmed, out SipNameAddress? address) ||
            !TryReadParameters(address.Parameters, out uint? expires, out double? q))
        {
            return false;
        }

        contact = new SipContact(address, expires, q);
        return true;
    }

    /// <summary>Returns <c>*</c> or the address in name-addr form.</summary>
    public override string ToString() => Address?.ToString() ?? "*";

    private static bool TryReadParameters(SipParameters parameters, out uint? expires, out double? q)
    {
        expires = null;
        q = null;
        if (parameters.TryGetValue("expires", out string? expiresText))
        {
            if (expiresText is null || !SipTextScanner.TryParseUInt32(expiresText, out uint value))
            {
                return false;
            }

            expires = value;
        }

        if (parameters.TryGetValue("q", out string? qText))
        {
            if (qText is null || !TryParseQValue(qText, out double value))
            {
                return false;
            }

            q = value;
        }

        return true;
    }

    /// <summary>Parses a qvalue: <c>( "0" [ "." 0*3DIGIT ] ) / ( "1" [ "." 0*3("0") ] )</c> (RFC 3261 section 25.1).</summary>
    internal static bool TryParseQValue(ReadOnlySpan<char> text, out double value)
    {
        value = 0;
        if (text.IsEmpty || text[0] is not ('0' or '1') || text.Length > 5)
        {
            return false;
        }

        if (text.Length > 1)
        {
            if (text[1] != '.')
            {
                return false;
            }

            foreach (char c in text[2..])
            {
                if (!SipTextScanner.IsDigit(c) || (text[0] == '1' && c != '0'))
                {
                    return false;
                }
            }
        }

        value = double.Parse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return true;
    }
}

/// <summary>The offsets of a name-addr's parts.</summary>
internal struct SipNameAddressRanges
{
    public SipTextRange DisplayName;
    public bool DisplayNameQuoted;
    public bool Angle;
    public SipTextRange Uri;
    public SipUriRanges UriRanges;
    public SipTextRange Tag;
}

/// <summary>The name-addr / addr-spec grammar of RFC 3261 section 25.1, scanned without allocating.</summary>
internal static class SipNameAddressSyntax
{
    /// <summary>
    /// Scans a single name-addr or addr-spec followed by generic parameters. Strict mode is the RFC grammar applied to the
    /// mandatory From and To headers (RFC 4475 sections 3.1.2.6, 3.1.2.14, 3.1.2.15); tolerant mode accepts whitespace inside
    /// angle brackets. Both accept a token display name directly followed by <c>&lt;</c> (RFC 4475 section 3.1.1.6) and
    /// UTF-8 in an unquoted display name.
    /// </summary>
    public static bool TryScan(
        ReadOnlySpan<char> text,
        bool strict,
        int maxParameters,
        List<SipParameter>? parameters,
        out SipNameAddressRanges ranges,
        out bool tooManyParameters)
    {
        ranges = default;
        ranges.DisplayName = SipTextRange.None;
        ranges.Tag = SipTextRange.None;
        tooManyParameters = false;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        if (scanner.AtEnd)
        {
            return false;
        }

        int angleOpen = -1;
        if (scanner.Current == '"')
        {
            if (!scanner.TryReadQuotedString(out SipTextRange quoted))
            {
                return false;
            }

            ranges.DisplayName = quoted;
            ranges.DisplayNameQuoted = true;
            scanner.SkipLws();
            if (scanner.Current != '<')
            {
                return false;
            }

            angleOpen = scanner.Position;
        }
        else
        {
            int lt = IndexOfUnquoted(scanner.Remaining, '<');
            if (lt >= 0)
            {
                angleOpen = scanner.Position + lt;
                ReadOnlySpan<char> display = text[scanner.Position..angleOpen];
                SipTextRange trimmed = SipTextScanner.TrimLwsRange(display);
                if (trimmed.Length > 0)
                {
                    if (!IsTokenSequence(trimmed.Slice(display)))
                    {
                        return false;
                    }

                    ranges.DisplayName = trimmed.Offset(scanner.Position);
                }
            }
        }

        if (angleOpen >= 0)
        {
            int close = text[angleOpen..].IndexOf('>');
            if (close < 0)
            {
                return false;
            }

            ReadOnlySpan<char> inner = text.Slice(angleOpen + 1, close - 1);
            SipTextRange uri = new(angleOpen + 1, inner.Length);
            if (!strict)
            {
                uri = SipTextScanner.TrimLwsRange(inner).Offset(angleOpen + 1);
            }

            if (uri.Length == 0)
            {
                return false;
            }

            ranges.Uri = uri;
            ranges.Angle = true;
            scanner.Position = angleOpen + close + 1;
        }
        else
        {
            // addr-spec: the URI ends at the first ';' or whitespace; parameters after it belong to the header.
            int start = scanner.Position;
            int end = start;
            while (end < text.Length && text[end] != ';' && !SipTextScanner.IsLws(text[end]))
            {
                end++;
            }

            if (end == start)
            {
                return false;
            }

            ranges.Uri = new SipTextRange(start, end - start);
            scanner.Position = end;
        }

        if (!SipUriSyntax.TryScan(ranges.Uri.Slice(text), maxParameters, out ranges.UriRanges, out tooManyParameters))
        {
            return false;
        }

        // A URI with headers must be in name-addr form (RFC 4475 section 3.1.2.13).
        if (!ranges.Angle && ranges.UriRanges.Headers.IsPresent)
        {
            return false;
        }

        if (!SipParameterSyntax.TryScan(ref scanner, strict, maxParameters, parameters, out SipTextRange tag, out tooManyParameters))
        {
            return false;
        }

        ranges.Tag = tag;
        return true;
    }

    /// <summary>Gets whether <paramref name="text"/> is tokens separated by LWS (UTF-8 octets tolerated).</summary>
    private static bool IsTokenSequence(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (!(SipTextScanner.IsTokenChar(c) || SipTextScanner.IsLws(c) || c >= 0x80))
            {
                return false;
            }
        }

        return true;
    }

    private static int IndexOfUnquoted(ReadOnlySpan<char> text, char target)
    {
        bool quoted = false;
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
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == target)
            {
                return i;
            }
        }

        return -1;
    }
}
