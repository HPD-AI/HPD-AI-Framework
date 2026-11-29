#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>The scheme of a <see cref="SipUri"/>.</summary>
public enum SipUriScheme
{
    /// <summary><c>sip</c> (RFC 3261 section 19.1).</summary>
    Sip = 0,

    /// <summary><c>sips</c>: every hop secured with TLS (RFC 3261 section 19.1).</summary>
    Sips = 1,

    /// <summary><c>tel</c> (RFC 3966).</summary>
    Tel = 2,

    /// <summary>Any other absolute URI, kept with its opaque text (RFC 4475 sections 3.3.2-3.3.4).</summary>
    Other = 3
}

/// <summary>What the host of a <see cref="SipUri"/> or <see cref="SipVia"/> is.</summary>
public enum SipHostKind
{
    /// <summary>No host: <c>tel</c> and other non-SIP URIs.</summary>
    None = 0,

    /// <summary>A host name.</summary>
    Domain = 1,

    /// <summary>An IPv4 address.</summary>
    IPv4 = 2,

    /// <summary>An IPv6 address (written in brackets, stored without them).</summary>
    IPv6 = 3
}

/// <summary>
/// An immutable SIP, SIPS, tel, or other absolute URI (RFC 3261 sections 19.1 and 25.1, RFC 3966). Parsed URIs keep their
/// original text, so <see cref="ToString"/> reproduces them exactly; URIs built or changed through the <c>With</c> methods
/// are written in canonical escaped form. Equality follows RFC 3261 section 19.1.4 (sip/sips) and RFC 3966 section 4 (tel).
/// </summary>
public sealed class SipUri : IEquatable<SipUri>
{
    private readonly string? rawUser;
    private readonly string? rawPassword;
    private string? text;
    private string? canonicalUserInfo;

    private SipUri(
        SipUriScheme scheme,
        string schemeName,
        string? user,
        string? rawUser,
        string? password,
        string? rawPassword,
        string host,
        SipHostKind hostKind,
        int? port,
        SipParameters parameters,
        SipParameters headers,
        string? opaque,
        string? text)
    {
        Scheme = scheme;
        SchemeName = schemeName;
        User = user;
        this.rawUser = rawUser;
        Password = password;
        this.rawPassword = rawPassword;
        Host = host;
        HostKind = hostKind;
        Port = port;
        Parameters = parameters;
        Headers = headers;
        Opaque = opaque;
        this.text = text;
    }

    /// <summary>Gets the scheme.</summary>
    public SipUriScheme Scheme { get; }

    /// <summary>Gets the scheme name in lower case: <c>sip</c>, <c>sips</c>, <c>tel</c>, or the scheme token.</summary>
    public string SchemeName { get; }

    /// <summary>Gets the %-decoded user part of a sip/sips URI, or null when absent.</summary>
    public string? User { get; }

    /// <summary>Gets the %-decoded password of a sip/sips URI, or null when absent.</summary>
    public string? Password { get; }

    /// <summary>Gets the host of a sip/sips URI as written (IPv6 without brackets), or an empty string for other schemes.</summary>
    public string Host { get; }

    /// <summary>Gets what <see cref="Host"/> is.</summary>
    public SipHostKind HostKind { get; }

    /// <summary>Gets the explicit port, or null when the URI has none.</summary>
    public int? Port { get; }

    /// <summary>Gets the URI parameters (<c>;name=value</c>), %-decoded; for tel URIs the RFC 3966 parameters.</summary>
    public SipParameters Parameters { get; }

    /// <summary>Gets the URI headers (<c>?name=value&amp;...</c>), %-decoded.</summary>
    public SipParameters Headers { get; }

    /// <summary>Gets the telephone number of a tel URI, or everything after the colon of an other-scheme URI, as written; null for sip/sips.</summary>
    public string? Opaque { get; }

    /// <summary>Gets the <c>transport</c> parameter, or null.</summary>
    public string? Transport => Parameters["transport"];

    /// <summary>Gets whether the <c>lr</c> parameter is present (RFC 3261 section 19.1.1, loose routing).</summary>
    public bool LooseRouting => Parameters.Contains("lr");

    /// <summary>Gets the <c>maddr</c> parameter, or null.</summary>
    public string? MaddrParameter => Parameters["maddr"];

    /// <summary>Gets whether the scheme is sips.</summary>
    public bool IsSecure => Scheme == SipUriScheme.Sips;

    /// <summary>Gets whether the scheme is sip or sips.</summary>
    public bool IsSip => Scheme is SipUriScheme.Sip or SipUriScheme.Sips;

    /// <summary>Parses a URI. The text must be exactly the URI, without surrounding whitespace or angle brackets.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipUri? uri)
    {
        if (!SipUriSyntax.TryScan(text, SipParameterSyntax.DefaultMaxParameters, out SipUriRanges ranges, out _))
        {
            uri = null;
            return false;
        }

        uri = FromRanges(text, ranges, null);
        return uri is not null;
    }

    /// <summary>Parses a URI or throws <see cref="FormatException"/>.</summary>
    public static SipUri Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out SipUri? uri) ? uri : throw new FormatException($"'{text}' is not a valid URI.");
    }

    /// <summary>Creates a sip or sips URI.</summary>
    /// <param name="scheme"><see cref="SipUriScheme.Sip"/> or <see cref="SipUriScheme.Sips"/>.</param>
    /// <param name="user">The user part, unescaped, or null.</param>
    /// <param name="host">A host name, IPv4 address, or IPv6 address (with or without brackets).</param>
    /// <param name="port">The port, or null for none.</param>
    /// <param name="parameters">URI parameters, unescaped, or null.</param>
    /// <exception cref="ArgumentException">The scheme is not sip/sips, or the host or port is invalid.</exception>
    public static SipUri Create(SipUriScheme scheme, string? user, string host, int? port = null, SipParameters? parameters = null)
    {
        if (scheme is not (SipUriScheme.Sip or SipUriScheme.Sips))
        {
            throw new ArgumentException("Create builds sip and sips URIs; use CreateTel for tel URIs.", nameof(scheme));
        }

        (string normalizedHost, SipHostKind kind) = ValidateHost(host);
        ValidatePort(port);
        if (user is { Length: 0 })
        {
            throw new ArgumentException("The user part must not be empty; pass null for none.", nameof(user));
        }

        return new SipUri(
            scheme, scheme == SipUriScheme.Sip ? "sip" : "sips", user, null, null, null, normalizedHost, kind, port,
            parameters ?? SipParameters.Empty, SipParameters.Empty, null, null);
    }

    /// <summary>Creates a tel URI (RFC 3966) for a global (<c>+</c>...) or local number.</summary>
    /// <exception cref="ArgumentException">The number is not a telephone-subscriber.</exception>
    public static SipUri CreateTel(string number, SipParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(number);
        if (!SipUriSyntax.IsTelephoneNumber(number))
        {
            throw new ArgumentException($"'{number}' is not a telephone number.", nameof(number));
        }

        return new SipUri(
            SipUriScheme.Tel, "tel", null, null, null, null, string.Empty, SipHostKind.None, null,
            parameters ?? SipParameters.Empty, SipParameters.Empty, number, null);
    }

    /// <summary>Returns a copy with the user part replaced (null removes the user and password).</summary>
    public SipUri WithUser(string? user)
    {
        RequireSip();
        if (user is { Length: 0 })
        {
            throw new ArgumentException("The user part must not be empty; pass null for none.", nameof(user));
        }

        return new SipUri(
            Scheme, SchemeName, user, null, user is null ? null : Password, user is null ? null : rawPassword,
            Host, HostKind, Port, Parameters, Headers, null, null);
    }

    /// <summary>Returns a copy with the host and port replaced.</summary>
    public SipUri WithHostPort(string host, int? port)
    {
        RequireSip();
        (string normalizedHost, SipHostKind kind) = ValidateHost(host);
        ValidatePort(port);
        return new SipUri(Scheme, SchemeName, User, rawUser, Password, rawPassword, normalizedHost, kind, port, Parameters, Headers, null, null);
    }

    /// <summary>Returns a copy with the URI parameter set (null makes it a flag).</summary>
    public SipUri WithParameter(string name, string? value) =>
        new(Scheme, SchemeName, User, rawUser, Password, rawPassword, Host, HostKind, Port, Parameters.With(name, value), Headers, Opaque, null);

    /// <summary>Returns a copy without the URI parameter.</summary>
    public SipUri WithoutParameter(string name) =>
        new(Scheme, SchemeName, User, rawUser, Password, rawPassword, Host, HostKind, Port, Parameters.Without(name), Headers, Opaque, null);

    /// <summary>Returns a copy with the URI headers replaced (RFC 3261 section 19.1.1).</summary>
    public SipUri WithHeaders(SipParameters headers)
    {
        RequireSip();
        ArgumentNullException.ThrowIfNull(headers);
        return new SipUri(Scheme, SchemeName, User, rawUser, Password, rawPassword, Host, HostKind, Port, Parameters, headers, null, null);
    }

    /// <summary>Returns a copy with the scheme switched between sip and sips.</summary>
    public SipUri WithScheme(SipUriScheme scheme)
    {
        RequireSip();
        if (scheme is not (SipUriScheme.Sip or SipUriScheme.Sips))
        {
            throw new ArgumentException("Only sip and sips can be switched.", nameof(scheme));
        }

        return new SipUri(
            scheme, scheme == SipUriScheme.Sip ? "sip" : "sips", User, rawUser, Password, rawPassword, Host, HostKind, Port,
            Parameters, Headers, null, null);
    }

    /// <inheritdoc />
    public bool Equals([NotNullWhen(true)] SipUri? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Scheme != other.Scheme)
        {
            return false;
        }

        return Scheme switch
        {
            SipUriScheme.Sip or SipUriScheme.Sips => SipEquals(other),
            SipUriScheme.Tel => TelEquals(other),
            _ => string.Equals(SchemeName, other.SchemeName, StringComparison.Ordinal) &&
                 string.Equals(Opaque, other.Opaque, StringComparison.Ordinal)
        };
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SipUri other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Scheme);
        switch (Scheme)
        {
            case SipUriScheme.Sip or SipUriScheme.Sips:
                hash.Add(CanonicalUserInfo, StringComparer.Ordinal);
                hash.Add(HostKind == SipHostKind.Domain ? Host : SipHost.Normalize(Host, HostKind), StringComparer.OrdinalIgnoreCase);
                hash.Add(Port);
                break;
            case SipUriScheme.Tel:
                hash.Add(SipUriSyntax.StripVisualSeparators(Opaque ?? string.Empty), StringComparer.OrdinalIgnoreCase);
                break;
            default:
                hash.Add(Opaque, StringComparer.Ordinal);
                break;
        }

        return hash.ToHashCode();
    }

    /// <summary>Returns the URI text: the original text for parsed URIs, the canonical escaped form otherwise.</summary>
    public override string ToString() => text ??= Build();

    internal static SipUri? FromRanges(ReadOnlySpan<char> source, in SipUriRanges ranges, string? sourceString)
    {
        string text = sourceString ?? source.ToString();
        switch (ranges.Scheme)
        {
            case SipUriScheme.Sip or SipUriScheme.Sips:
            {
                string? rawUser = ranges.User.IsPresent ? ranges.User.Slice(source).ToString() : null;
                string? rawPassword = ranges.Password.IsPresent ? ranges.Password.Slice(source).ToString() : null;
                string? user = null;
                string? password = null;
                if ((rawUser is not null && !SipEscaping.TryDecode(rawUser, out user!)) ||
                    (rawPassword is not null && !SipEscaping.TryDecode(rawPassword, out password!)))
                {
                    return null;
                }

                if (!SipUriSyntax.TryReadUriParameters(ranges.Parameters.Slice(source), headers: false, out SipParameters parameters) ||
                    !SipUriSyntax.TryReadUriParameters(ranges.Headers.Slice(source), headers: true, out SipParameters headers))
                {
                    return null;
                }

                return new SipUri(
                    ranges.Scheme, ranges.Scheme == SipUriScheme.Sip ? "sip" : "sips", user, rawUser, password, rawPassword,
                    ranges.Host.Slice(source).ToString(), ranges.HostKind, ranges.Port >= 0 ? ranges.Port : null,
                    parameters, headers, null, text);
            }

            case SipUriScheme.Tel:
            {
                if (!SipUriSyntax.TryReadUriParameters(ranges.Parameters.Slice(source), headers: false, out SipParameters parameters))
                {
                    return null;
                }

                return new SipUri(
                    SipUriScheme.Tel, "tel", null, null, null, null, string.Empty, SipHostKind.None, null, parameters,
                    SipParameters.Empty, ranges.Opaque.Slice(source).ToString(), text);
            }

            default:
                return new SipUri(
                    SipUriScheme.Other, ranges.SchemeName.Slice(source).ToString().ToLowerInvariant(), null, null, null, null,
                    string.Empty, SipHostKind.None, null, SipParameters.Empty, SipParameters.Empty,
                    ranges.Opaque.Slice(source).ToString(), text);
        }
    }

    private string CanonicalUserInfo => canonicalUserInfo ??= BuildCanonicalUserInfo();

    private string BuildCanonicalUserInfo()
    {
        if (User is null)
        {
            return string.Empty;
        }

        string user = SipEscaping.CanonicalizeUserInfo(rawUser ?? SipEscaping.Encode(User, SipEscapeSet.User));
        if (Password is null)
        {
            return user + "@";
        }

        return user + ":" + SipEscaping.CanonicalizeUserInfo(rawPassword ?? SipEscaping.Encode(Password, SipEscapeSet.Password)) + "@";
    }

    private bool SipEquals(SipUri other)
    {
        // RFC 3261 19.1.4: userinfo case-sensitive with unreserved escapes resolved; host case-insensitive; ports must
        // both be absent or equal.
        if (!string.Equals(CanonicalUserInfo, other.CanonicalUserInfo, StringComparison.Ordinal) ||
            Port != other.Port ||
            !SipHost.HostsEqual(Host, HostKind, other.Host, other.HostKind))
        {
            return false;
        }

        // Parameters present in both must match; user, ttl, method, maddr, and transport present in only one never match.
        foreach (SipParameter parameter in Parameters)
        {
            if (other.Parameters.TryGetValue(parameter.Name, out string? otherValue))
            {
                if (!string.Equals(parameter.Value, otherValue, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            else if (IsDefaultBearingParameter(parameter.Name))
            {
                return false;
            }
        }

        foreach (SipParameter parameter in other.Parameters)
        {
            if (!Parameters.Contains(parameter.Name) && IsDefaultBearingParameter(parameter.Name))
            {
                return false;
            }
        }

        // Headers are never ignored: the same set, each matching.
        if (Headers.Count != other.Headers.Count)
        {
            return false;
        }

        foreach (SipParameter header in Headers)
        {
            if (!other.Headers.TryGetValue(header.Name, out string? otherValue) ||
                !string.Equals(header.Value ?? string.Empty, otherValue ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private bool TelEquals(SipUri other)
    {
        // RFC 3966 section 4: numbers compared without visual separators, case-insensitively; parameters as sets.
        if (!SipUriSyntax.StripVisualSeparators(Opaque ?? string.Empty)
                .Equals(SipUriSyntax.StripVisualSeparators(other.Opaque ?? string.Empty), StringComparison.OrdinalIgnoreCase) ||
            Parameters.Count != other.Parameters.Count)
        {
            return false;
        }

        foreach (SipParameter parameter in Parameters)
        {
            if (!other.Parameters.TryGetValue(parameter.Name, out string? otherValue) ||
                !string.Equals(parameter.Value, otherValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDefaultBearingParameter(string name) =>
        name.Equals("user", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ttl", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("method", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("maddr", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("transport", StringComparison.OrdinalIgnoreCase);

    private string Build()
    {
        var builder = new StringBuilder(64);
        builder.Append(SchemeName).Append(':');
        switch (Scheme)
        {
            case SipUriScheme.Sip or SipUriScheme.Sips:
                if (User is not null)
                {
                    builder.Append(rawUser ?? SipEscaping.Encode(User, SipEscapeSet.User));
                    if (Password is not null)
                    {
                        builder.Append(':').Append(rawPassword ?? SipEscaping.Encode(Password, SipEscapeSet.Password));
                    }

                    builder.Append('@');
                }

                if (HostKind == SipHostKind.IPv6)
                {
                    builder.Append('[').Append(Host).Append(']');
                }
                else
                {
                    builder.Append(Host);
                }

                if (Port is int port)
                {
                    builder.Append(':').Append(port);
                }

                Parameters.AppendUriForm(builder, headers: false);
                Headers.AppendUriForm(builder, headers: true);
                break;
            case SipUriScheme.Tel:
                builder.Append(Opaque);
                Parameters.AppendUriForm(builder, headers: false);
                break;
            default:
                builder.Append(Opaque);
                break;
        }

        return builder.ToString();
    }

    private void RequireSip()
    {
        if (!IsSip)
        {
            throw new InvalidOperationException($"This operation applies to sip and sips URIs, not '{SchemeName}'.");
        }
    }

    private static (string Host, SipHostKind Kind) ValidateHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        ReadOnlySpan<char> span = host;
        if (span.Length > 2 && span[0] == '[' && span[^1] == ']')
        {
            span = span[1..^1];
        }

        SipHostKind kind = SipHost.Classify(span);
        if (kind == SipHostKind.None)
        {
            throw new ArgumentException($"'{host}' is not a valid host.", nameof(host));
        }

        return (span.Length == host.Length ? host : span.ToString(), kind);
    }

    private static void ValidatePort(int? port)
    {
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "The port must be between 0 and 65535.");
        }
    }
}

/// <summary>The offsets of a URI's components inside the scanned text.</summary>
internal struct SipUriRanges
{
    public SipUriScheme Scheme;
    public SipTextRange SchemeName;
    public SipTextRange User;
    public SipTextRange Password;
    public SipTextRange Host;
    public SipHostKind HostKind;
    public int Port;
    public SipTextRange Parameters;
    public SipTextRange Headers;
    public SipTextRange Opaque;
}

/// <summary>
/// The URI grammar of RFC 3261 section 25.1 (sip, sips, absoluteURI) and RFC 3966 (tel), scanned without allocating.
/// </summary>
internal static class SipUriSyntax
{
    /// <summary>
    /// Scans <paramref name="text"/> as one complete URI. Tolerances (pjsip <c>sip_parser.c:430-436</c> and <c>:48</c>):
    /// <c>#</c> in the user part, <c>_</c> in host names, unescaped <c>@</c> in parameter and header values (a Call-ID in
    /// an embedded Replaces), and the RFC 5118 section 4.10 extra colon in IPv6 references. The user part ends at the
    /// first <c>@</c> reached while every char before it can belong to userinfo, so an <c>@</c> after the host never
    /// splits it.
    /// </summary>
    public static bool TryScan(ReadOnlySpan<char> text, int maxParameters, out SipUriRanges ranges, out bool tooManyParameters)
    {
        ranges = default;
        ranges.Port = -1;
        ranges.User = ranges.Password = ranges.Host = ranges.Parameters = ranges.Headers = ranges.Opaque = SipTextRange.None;
        tooManyParameters = false;

        int colon = text.IndexOf(':');
        if (colon <= 0 || !SipTextScanner.IsAlpha(text[0]))
        {
            return false;
        }

        for (int i = 1; i < colon; i++)
        {
            if (!SipTextScanner.IsSchemeChar(text[i]))
            {
                return false;
            }
        }

        ReadOnlySpan<char> scheme = text[..colon];
        ranges.SchemeName = new SipTextRange(0, colon);
        int start = colon + 1;
        if (SipTextScanner.EqualsIgnoreCase(scheme, "sip") || SipTextScanner.EqualsIgnoreCase(scheme, "sips"))
        {
            ranges.Scheme = scheme.Length == 3 ? SipUriScheme.Sip : SipUriScheme.Sips;
            return TryScanSip(text, start, maxParameters, ref ranges, ref tooManyParameters);
        }

        if (SipTextScanner.EqualsIgnoreCase(scheme, "tel"))
        {
            ranges.Scheme = SipUriScheme.Tel;
            return TryScanTel(text, start, maxParameters, ref ranges, ref tooManyParameters);
        }

        ranges.Scheme = SipUriScheme.Other;
        ReadOnlySpan<char> opaque = text[start..];
        if (opaque.IsEmpty)
        {
            return false;
        }

        foreach (char c in opaque)
        {
            if (c <= 0x20 || c >= 0x7F || c is '<' or '>' or '"')
            {
                return false;
            }
        }

        ranges.Opaque = new SipTextRange(start, opaque.Length);
        return true;
    }

    /// <summary>Gets whether <paramref name="number"/> is an RFC 3966 global or local number (local numbers without phone-context are tolerated).</summary>
    public static bool IsTelephoneNumber(ReadOnlySpan<char> number)
    {
        if (number.IsEmpty)
        {
            return false;
        }

        bool global = number[0] == '+';
        bool anyDigit = false;
        foreach (char c in global ? number[1..] : number)
        {
            if (SipTextScanner.IsDigit(c) || (!global && (SipTextScanner.IsHex(c) || c is '*' or '#')))
            {
                anyDigit = true;
            }
            else if (c is not ('-' or '.' or '(' or ')'))
            {
                return false;
            }
        }

        return anyDigit;
    }

    /// <summary>Removes RFC 3966 visual separators (<c>- . ( )</c>).</summary>
    public static string StripVisualSeparators(string number)
    {
        if (number.AsSpan().IndexOfAny("-.()") < 0)
        {
            return number;
        }

        var builder = new StringBuilder(number.Length);
        foreach (char c in number)
        {
            if (c is not ('-' or '.' or '(' or ')'))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Reads <c>;name[=value]</c> URI parameters or <c>?name=value&amp;...</c> URI headers, %-decoded.</summary>
    public static bool TryReadUriParameters(ReadOnlySpan<char> text, bool headers, out SipParameters parameters)
    {
        parameters = SipParameters.Empty;
        if (text.IsEmpty)
        {
            return true;
        }

        var list = new List<SipParameter>();
        char separator = headers ? '&' : ';';
        int index = 0;
        if (!headers)
        {
            // Parameters text starts with ';'.
            index = 1;
        }

        while (index <= text.Length)
        {
            int end = text[index..].IndexOf(separator);
            ReadOnlySpan<char> item = end < 0 ? text[index..] : text.Slice(index, end);
            int equals = item.IndexOf('=');
            ReadOnlySpan<char> name = equals < 0 ? item : item[..equals];
            if (!SipEscaping.TryDecode(name, out string decodedName))
            {
                return false;
            }

            string? value = null;
            if (equals >= 0 && !SipEscaping.TryDecode(item[(equals + 1)..], out value!))
            {
                return false;
            }

            list.Add(new SipParameter(decodedName, value));
            if (end < 0)
            {
                break;
            }

            index += end + 1;
        }

        parameters = SipParameters.FromList(list);
        return true;
    }

    private static bool TryScanSip(ReadOnlySpan<char> text, int start, int maxParameters, ref SipUriRanges ranges, ref bool tooMany)
    {
        int position = start;

        // userinfo: the first '@' reached while every char so far can belong to userinfo (RFC 3261 25.1); '@' is not
        // allowed unescaped in parameters or headers, so this never splits inside them.
        int at = -1;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '@')
            {
                at = i;
                break;
            }

            if (!(SipTextScanner.IsUserChar(c) || c is ':' or '%' or '#'))
            {
                break;
            }
        }

        if (at >= 0)
        {
            ReadOnlySpan<char> userInfo = text[start..at];
            int passwordColon = userInfo.IndexOf(':');
            ReadOnlySpan<char> user = passwordColon < 0 ? userInfo : userInfo[..passwordColon];
            if (user.IsEmpty || !SipEscaping.IsValidEscaped(user, static c => SipTextScanner.IsUserChar(c) || c == '#'))
            {
                return false;
            }

            ranges.User = new SipTextRange(start, user.Length);
            if (passwordColon >= 0)
            {
                ReadOnlySpan<char> password = userInfo[(passwordColon + 1)..];
                if (!SipEscaping.IsValidEscaped(password, SipTextScanner.IsPasswordChar))
                {
                    return false;
                }

                ranges.Password = new SipTextRange(start + passwordColon + 1, password.Length);
            }

            position = at + 1;
        }

        // host
        if (position >= text.Length)
        {
            return false;
        }

        if (text[position] == '[')
        {
            int close = text[position..].IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            ReadOnlySpan<char> address = text.Slice(position + 1, close - 1);
            if (!SipHost.IsValidIPv6(address))
            {
                return false;
            }

            ranges.Host = new SipTextRange(position + 1, address.Length);
            ranges.HostKind = SipHostKind.IPv6;
            position += close + 1;
        }
        else
        {
            int hostStart = position;
            while (position < text.Length && SipTextScanner.IsHostChar(text[position]))
            {
                position++;
            }

            ReadOnlySpan<char> host = text[hostStart..position];
            SipHostKind kind = SipHost.Classify(host);
            if (kind is SipHostKind.None or SipHostKind.IPv6)
            {
                return false;
            }

            ranges.Host = new SipTextRange(hostStart, host.Length);
            ranges.HostKind = kind;
        }

        // port
        if (position < text.Length && text[position] == ':')
        {
            int portStart = ++position;
            while (position < text.Length && SipTextScanner.IsDigit(text[position]))
            {
                position++;
            }

            if (position == portStart || position - portStart > 5 ||
                !SipTextScanner.TryParseDecimal(text[portStart..position], 65535, out ulong port))
            {
                return false;
            }

            ranges.Port = (int)port;
        }

        // uri-parameters
        if (position < text.Length && text[position] == ';')
        {
            int parametersStart = position;
            int count = 0;
            while (position < text.Length && text[position] == ';')
            {
                position++;
                int nameStart = position;
                while (position < text.Length && IsParamOrEscape(text[position]))
                {
                    position++;
                }

                if (position == nameStart)
                {
                    return false;
                }

                if (++count > maxParameters)
                {
                    tooMany = true;
                    return false;
                }

                if (position < text.Length && text[position] == '=')
                {
                    int valueStart = ++position;
                    while (position < text.Length && (IsParamOrEscape(text[position]) || text[position] == '@'))
                    {
                        position++;
                    }

                    if (position == valueStart)
                    {
                        return false;
                    }
                }
            }

            ReadOnlySpan<char> parameters = text[parametersStart..position];
            if (!SipEscaping.IsValidEscaped(parameters, static c => SipTextScanner.IsParamChar(c) || c is ';' or '=' or '@'))
            {
                return false;
            }

            ranges.Parameters = new SipTextRange(parametersStart, position - parametersStart);
        }

        // headers
        if (position < text.Length && text[position] == '?')
        {
            int headersStart = ++position;
            int count = 0;
            while (true)
            {
                int nameStart = position;
                while (position < text.Length && IsHeaderOrEscape(text[position]))
                {
                    position++;
                }

                if (position == nameStart || position >= text.Length || text[position] != '=')
                {
                    return false;
                }

                if (++count > maxParameters)
                {
                    tooMany = true;
                    return false;
                }

                position++;
                while (position < text.Length && (IsHeaderOrEscape(text[position]) || text[position] == '@'))
                {
                    position++;
                }

                if (position < text.Length && text[position] == '&')
                {
                    position++;
                    continue;
                }

                break;
            }

            ReadOnlySpan<char> headers = text[headersStart..position];
            if (!SipEscaping.IsValidEscaped(headers, static c => SipTextScanner.IsHeaderChar(c) || c is '=' or '&' or '@'))
            {
                return false;
            }

            ranges.Headers = new SipTextRange(headersStart, position - headersStart);
        }

        return position == text.Length;
    }

    private static bool TryScanTel(ReadOnlySpan<char> text, int start, int maxParameters, ref SipUriRanges ranges, ref bool tooMany)
    {
        int semicolon = text[start..].IndexOf(';');
        int numberEnd = semicolon < 0 ? text.Length : start + semicolon;
        if (!IsTelephoneNumber(text[start..numberEnd]))
        {
            return false;
        }

        ranges.Opaque = new SipTextRange(start, numberEnd - start);
        if (numberEnd == text.Length)
        {
            return true;
        }

        ReadOnlySpan<char> parameters = text[numberEnd..];
        int count = 0;
        for (int i = 0; i < parameters.Length; i++)
        {
            char c = parameters[i];
            if (c == ';')
            {
                if (i + 1 >= parameters.Length || parameters[i + 1] is ';' or '=')
                {
                    return false;
                }

                if (++count > maxParameters)
                {
                    tooMany = true;
                    return false;
                }
            }
        }

        if (!SipEscaping.IsValidEscaped(parameters, static c => SipTextScanner.IsParamChar(c) || c is ';' or '='))
        {
            return false;
        }

        ranges.Parameters = new SipTextRange(numberEnd, parameters.Length);
        return true;
    }

    private static bool IsParamOrEscape(char c) => SipTextScanner.IsParamChar(c) || c == '%';

    private static bool IsHeaderOrEscape(char c) => SipTextScanner.IsHeaderChar(c) || c == '%';
}

/// <summary>Host classification, IP literal parsing, and comparison without allocation.</summary>
internal static class SipHost
{
    /// <summary>Classifies a host written without brackets; <see cref="SipHostKind.None"/> when invalid.</summary>
    public static SipHostKind Classify(ReadOnlySpan<char> host)
    {
        if (host.IsEmpty)
        {
            return SipHostKind.None;
        }

        if (TryParseIPv4(host, out _))
        {
            return SipHostKind.IPv4;
        }

        if (host.IndexOf(':') >= 0)
        {
            return IsValidIPv6(host) ? SipHostKind.IPv6 : SipHostKind.None;
        }

        foreach (char c in host)
        {
            if (!SipTextScanner.IsHostChar(c))
            {
                return SipHostKind.None;
            }
        }

        // A host name label must not start with '-' or '.'.
        return host[0] is '-' or '.' ? SipHostKind.None : SipHostKind.Domain;
    }

    /// <summary>Gets whether <paramref name="text"/> is an IPv6 address (RFC 4291 text form, RFC 5118 section 4.10 tolerated).</summary>
    public static bool IsValidIPv6(ReadOnlySpan<char> text)
    {
        Span<byte> bytes = stackalloc byte[16];
        return TryParseIPv6(text, bytes);
    }

    /// <summary>Parses dotted-quad IPv4 (four decimal parts of 1-3 digits, each at most 255).</summary>
    public static bool TryParseIPv4(ReadOnlySpan<char> text, out uint address)
    {
        address = 0;
        int parts = 0;
        int position = 0;
        while (parts < 4)
        {
            int start = position;
            int value = 0;
            while (position < text.Length && SipTextScanner.IsDigit(text[position]) && position - start < 3)
            {
                value = (value * 10) + (text[position] - '0');
                position++;
            }

            if (position == start || value > 255)
            {
                return false;
            }

            address = (address << 8) | (uint)value;
            parts++;
            if (parts < 4)
            {
                if (position >= text.Length || text[position] != '.')
                {
                    return false;
                }

                position++;
            }
        }

        return position == text.Length;
    }

    /// <summary>Parses an IPv6 address into 16 bytes, tolerating the extra colon before an embedded IPv4 address (RFC 5118 section 4.10).</summary>
    public static bool TryParseIPv6(ReadOnlySpan<char> text, Span<byte> destination)
    {
        if (text.IsEmpty || text.Length > 64)
        {
            return false;
        }

        int triple = text.IndexOf(":::");
        if (triple >= 0)
        {
            ReadOnlySpan<char> tail = text[(triple + 3)..];
            if (tail.IndexOf(':') >= 0 || tail.IndexOf('.') < 0)
            {
                return false;
            }

            Span<char> repaired = stackalloc char[text.Length - 1];
            text[..(triple + 2)].CopyTo(repaired);
            tail.CopyTo(repaired[(triple + 2)..]);
            return TryParseIPv6(repaired, destination);
        }

        Span<ushort> groups = stackalloc ushort[8];
        int count = 0;
        int gap = -1;
        int position = 0;
        if (text.StartsWith("::"))
        {
            gap = 0;
            position = 2;
        }
        else if (text[0] == ':')
        {
            return false;
        }

        while (position < text.Length)
        {
            if (count >= 8)
            {
                return false;
            }

            int start = position;
            int value = 0;
            while (position < text.Length && position - start < 4 && SipTextScanner.IsHex(text[position]))
            {
                value = (value << 4) | HexValue(text[position]);
                position++;
            }

            if (position < text.Length && text[position] == '.')
            {
                if (count > 6 || !TryParseIPv4(text[start..], out uint v4))
                {
                    return false;
                }

                groups[count++] = (ushort)(v4 >> 16);
                groups[count++] = (ushort)v4;
                position = text.Length;
                break;
            }

            if (position == start)
            {
                return false;
            }

            groups[count++] = (ushort)value;
            if (position == text.Length)
            {
                break;
            }

            if (text[position] != ':')
            {
                return false;
            }

            position++;
            if (position < text.Length && text[position] == ':')
            {
                if (gap >= 0)
                {
                    return false;
                }

                gap = count;
                position++;
            }
            else if (position == text.Length)
            {
                return false;
            }
        }

        if ((gap < 0 && count != 8) || (gap >= 0 && count > 7))
        {
            return false;
        }

        destination[..16].Clear();
        int tailCount = gap < 0 ? 0 : count - gap;
        int headCount = count - tailCount;
        for (int i = 0; i < headCount; i++)
        {
            destination[i * 2] = (byte)(groups[i] >> 8);
            destination[(i * 2) + 1] = (byte)groups[i];
        }

        for (int i = 0; i < tailCount; i++)
        {
            int target = 8 - tailCount + i;
            destination[target * 2] = (byte)(groups[headCount + i] >> 8);
            destination[(target * 2) + 1] = (byte)groups[headCount + i];
        }

        return true;
    }

    /// <summary>
    /// Gets whether <paramref name="host"/> (with or without brackets) is an unspecified address: <c>0.0.0.0</c>, <c>::</c>,
    /// or <c>::ffff:0.0.0.0</c>. These must never appear in a SIP header.
    /// </summary>
    public static bool IsUnspecified(ReadOnlySpan<char> host)
    {
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        if (TryParseIPv4(host, out uint v4))
        {
            return v4 == 0;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (host.IndexOf(':') < 0 || !TryParseIPv6(host, bytes))
        {
            return false;
        }

        bool mapped = bytes[10] == 0xFF && bytes[11] == 0xFF;
        for (int i = 0; i < 16; i++)
        {
            if (bytes[i] != 0 && !(mapped && i is 10 or 11))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Compares hosts: IP literals by address, names ASCII case-insensitively; a name never equals an address.</summary>
    public static bool HostsEqual(string a, SipHostKind aKind, string b, SipHostKind bKind)
    {
        if (aKind != bKind)
        {
            return false;
        }

        switch (aKind)
        {
            case SipHostKind.IPv4:
                return TryParseIPv4(a, out uint x) && TryParseIPv4(b, out uint y) && x == y;
            case SipHostKind.IPv6:
                Span<byte> first = stackalloc byte[16];
                Span<byte> second = stackalloc byte[16];
                return TryParseIPv6(a, first) && TryParseIPv6(b, second) && first.SequenceEqual(second);
            default:
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Returns a normalized text form of an IP literal for hashing.</summary>
    public static string Normalize(string host, SipHostKind kind)
    {
        if (kind == SipHostKind.IPv4 && TryParseIPv4(host, out uint v4))
        {
            return v4.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        Span<byte> bytes = stackalloc byte[16];
        return kind == SipHostKind.IPv6 && TryParseIPv6(host, bytes) ? Convert.ToHexString(bytes) : host;
    }

    private static int HexValue(char c) => SipTextScanner.IsDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10;
}
