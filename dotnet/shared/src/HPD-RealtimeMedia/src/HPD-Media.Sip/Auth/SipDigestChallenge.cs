#nullable enable

using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// One digest challenge from a <c>WWW-Authenticate</c> or <c>Proxy-Authenticate</c> header (RFC 3261 section 25.1
/// <c>challenge</c>, RFC 7616 section 3.3, RFC 8760 section 2.7).
/// </summary>
/// <remarks>
/// Parsing is tolerant where deployed servers differ: the scheme name and the <c>algorithm</c>, <c>stale</c>, and
/// <c>userhash</c> values compare without regard to case; <c>algorithm</c> may be quoted (libre's test vectors,
/// <c>re/test/sipauth.c:29</c>); parameters may be separated by commas, white space, or both (Asterisk writes
/// <c>a=b,c=d</c>, FreeSWITCH <c>a=b, c=d</c>); quoted strings honor backslash escapes; unknown parameters are ignored; a
/// header value may hold several challenges (<see cref="ParseAll"/>). A challenge without <c>realm</c> or <c>nonce</c> is
/// not usable and does not parse.
/// </remarks>
internal sealed class SipDigestChallenge
{
    private SipDigestChallenge(string realm, string nonce)
    {
        Realm = realm;
        Nonce = nonce;
    }

    /// <summary>Gets whether the challenge came in <c>Proxy-Authenticate</c> (answered with <c>Proxy-Authorization</c>).</summary>
    public bool IsProxy { get; private init; }

    /// <summary>Gets the realm, unquoted.</summary>
    public string Realm { get; }

    /// <summary>Gets the nonce, unquoted.</summary>
    public string Nonce { get; }

    /// <summary>Gets the opaque value to echo, unquoted, or null when the challenge had none.</summary>
    public string? Opaque { get; private init; }

    /// <summary>Gets the domain parameter, unquoted, or null.</summary>
    public string? Domain { get; private init; }

    /// <summary>Gets the charset parameter (RFC 7616: only <c>UTF-8</c>), or null.</summary>
    public string? Charset { get; private init; }

    /// <summary>
    /// Gets the <c>algorithm</c> value exactly as challenged (unquoted), or null when the challenge omitted it. The answer
    /// echoes it as is, and omits it when this is null (RFC 7616 section 3.4).
    /// </summary>
    public string? AlgorithmToken { get; private init; }

    /// <summary>
    /// Gets the algorithm: <see cref="SipDigestAlgorithm.Md5"/> when the challenge omitted it, or null when it names an
    /// algorithm this implementation does not know (such a challenge is ignored, RFC 7616 section 3.3).
    /// </summary>
    public SipDigestAlgorithm? Algorithm { get; private init; }

    /// <summary>Gets whether <c>stale=true</c>: the nonce expired and the same credentials may be retried with the new one.</summary>
    public bool Stale { get; private init; }

    /// <summary>Gets whether <c>userhash=true</c>: the server asks for H(username:realm) in place of the username (RFC 7616 section 3.4.4).</summary>
    public bool UserHash { get; private init; }

    /// <summary>Gets whether the challenge carried a <c>qop</c> parameter.</summary>
    public bool HasQop { get; private init; }

    /// <summary>Gets whether <c>qop</c> offers <c>auth</c>.</summary>
    public bool QopAuth { get; private init; }

    /// <summary>Gets whether <c>qop</c> offers <c>auth-int</c>.</summary>
    public bool QopAuthInt { get; private init; }

    /// <summary>
    /// Gets whether the challenge can be answered by this implementation: a known algorithm, and either no <c>qop</c> or a
    /// <c>qop</c> list with <c>auth</c> or <c>auth-int</c> (unknown qop values are ignored, RFC 7616 section 3.3).
    /// </summary>
    public bool IsUsable => Algorithm is not null && (!HasQop || QopAuth || QopAuthInt);

    /// <summary>Parses the first Digest challenge in <paramref name="value"/>.</summary>
    /// <param name="value">A <c>WWW-Authenticate</c> or <c>Proxy-Authenticate</c> header value.</param>
    /// <param name="proxy">True when the value came from <c>Proxy-Authenticate</c>.</param>
    /// <param name="challenge">The challenge, or null.</param>
    /// <returns>True when a Digest challenge with a realm and a nonce was found.</returns>
    public static bool TryParse(ReadOnlySpan<char> value, bool proxy, out SipDigestChallenge? challenge)
    {
        var reader = new SipAuthParamReader(value);
        while (reader.TryReadScheme(out ReadOnlySpan<char> scheme))
        {
            bool digest = scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase);
            challenge = ReadChallenge(ref reader, proxy, digest);
            if (challenge is not null)
            {
                return true;
            }
        }

        challenge = null;
        return false;
    }

    /// <summary>
    /// Parses every Digest challenge in <paramref name="value"/> into <paramref name="destination"/>, in order. Other schemes
    /// and unusable Digest challenges (no realm or nonce) are skipped.
    /// </summary>
    /// <returns>The number of challenges added.</returns>
    public static int ParseAll(ReadOnlySpan<char> value, bool proxy, List<SipDigestChallenge> destination)
    {
        int added = 0;
        var reader = new SipAuthParamReader(value);
        while (reader.TryReadScheme(out ReadOnlySpan<char> scheme))
        {
            bool digest = scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase);
            if (ReadChallenge(ref reader, proxy, digest) is { } challenge)
            {
                destination.Add(challenge);
                added++;
            }
        }

        return added;
    }

    /// <summary>
    /// Creates a challenge to send (server side). <paramref name="algorithm"/> is always written, and <c>qop</c> is written
    /// when <paramref name="qopAuth"/> is true.
    /// </summary>
    public static SipDigestChallenge Create(string realm, string nonce, SipDigestAlgorithm algorithm, bool qopAuth, bool stale, string? opaque = null, bool proxy = false) =>
        new(realm, nonce)
        {
            IsProxy = proxy,
            Opaque = opaque,
            AlgorithmToken = SipDigest.GetName(algorithm),
            Algorithm = algorithm,
            Stale = stale,
            HasQop = qopAuth,
            QopAuth = qopAuth
        };

    /// <summary>
    /// Formats the challenge as a header value: <c>Digest realm="...", nonce="...", opaque="...", stale=TRUE,
    /// algorithm=MD5, qop="auth"</c>. realm, domain, nonce, opaque, and qop are quoted; stale and algorithm are not
    /// (RFC 7616 section 3.3).
    /// </summary>
    public string ToHeaderValue()
    {
        var builder = new StringBuilder(160);
        builder.Append("Digest realm=");
        SipAuthParamWriter.AppendQuoted(builder, Realm);
        if (Domain is not null)
        {
            builder.Append(", domain=");
            SipAuthParamWriter.AppendQuoted(builder, Domain);
        }

        builder.Append(", nonce=");
        SipAuthParamWriter.AppendQuoted(builder, Nonce);
        if (Opaque is not null)
        {
            builder.Append(", opaque=");
            SipAuthParamWriter.AppendQuoted(builder, Opaque);
        }

        if (Stale)
        {
            // RFC 3261 section 25.1 writes stale = "true" / "false"; peers compare without regard to case.
            builder.Append(", stale=true");
        }

        if (AlgorithmToken is not null)
        {
            builder.Append(", algorithm=").Append(AlgorithmToken);
        }

        if (HasQop)
        {
            builder.Append(", qop=\"").Append(QopAuth && QopAuthInt ? "auth,auth-int" : QopAuthInt ? "auth-int" : "auth").Append('"');
        }

        if (UserHash)
        {
            builder.Append(", userhash=true");
        }

        return builder.ToString();
    }

    /// <inheritdoc/>
    public override string ToString() => ToHeaderValue();

    private static SipDigestChallenge? ReadChallenge(ref SipAuthParamReader reader, bool proxy, bool digest)
    {
        string? realm = null, nonce = null, opaque = null, domain = null, charset = null, algorithmToken = null;
        bool stale = false, userHash = false, hasQop = false, qopAuth = false, qopAuthInt = false, malformed = false;
        while (reader.TryReadParameter(out ReadOnlySpan<char> name, out SipAuthParamValue value))
        {
            if (!digest)
            {
                continue;
            }

            if (name.Equals("realm", StringComparison.OrdinalIgnoreCase))
            {
                realm ??= value.ToUnquotedString();
            }
            else if (name.Equals("nonce", StringComparison.OrdinalIgnoreCase))
            {
                nonce ??= value.ToUnquotedString();
            }
            else if (name.Equals("opaque", StringComparison.OrdinalIgnoreCase))
            {
                opaque ??= value.ToUnquotedString();
            }
            else if (name.Equals("domain", StringComparison.OrdinalIgnoreCase))
            {
                domain ??= value.ToUnquotedString();
            }
            else if (name.Equals("charset", StringComparison.OrdinalIgnoreCase))
            {
                charset ??= value.ToUnquotedString();
            }
            else if (name.Equals("algorithm", StringComparison.OrdinalIgnoreCase))
            {
                algorithmToken ??= value.ToUnquotedString();
            }
            else if (name.Equals("stale", StringComparison.OrdinalIgnoreCase))
            {
                stale = value.Raw.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (name.Equals("userhash", StringComparison.OrdinalIgnoreCase))
            {
                userHash = value.Raw.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (name.Equals("qop", StringComparison.OrdinalIgnoreCase))
            {
                hasQop = true;
                ReadQopList(value.Raw, ref qopAuth, ref qopAuthInt);
            }
        }

        malformed |= reader.Malformed;
        if (!digest || malformed || realm is null || nonce is null)
        {
            return null;
        }

        SipDigestAlgorithm? algorithm = SipDigestAlgorithm.Md5;
        if (algorithmToken is not null)
        {
            algorithm = SipDigest.TryParse(algorithmToken, out SipDigestAlgorithm parsed) ? parsed : null;
        }

        return new SipDigestChallenge(realm, nonce)
        {
            IsProxy = proxy,
            Opaque = opaque,
            Domain = domain,
            Charset = charset,
            AlgorithmToken = algorithmToken,
            Algorithm = algorithm,
            Stale = stale,
            UserHash = userHash,
            HasQop = hasQop,
            QopAuth = qopAuth,
            QopAuthInt = qopAuthInt
        };
    }

    // qop-options = "qop" EQUAL LDQUOT qop-value *("," qop-value) RDQUOT (RFC 3261 section 25.1); RFC 7616 writes
    // "auth, auth-int" with a space. Unknown values are ignored.
    private static void ReadQopList(ReadOnlySpan<char> list, ref bool auth, ref bool authInt)
    {
        foreach (Range range in list.Split(','))
        {
            ReadOnlySpan<char> item = list[range].Trim();
            if (item.Equals("auth", StringComparison.OrdinalIgnoreCase))
            {
                auth = true;
            }
            else if (item.Equals("auth-int", StringComparison.OrdinalIgnoreCase))
            {
                authInt = true;
            }
        }
    }
}

/// <summary>
/// The digest credentials in an <c>Authorization</c> or <c>Proxy-Authorization</c> header (RFC 3261 section 25.1
/// <c>credentials</c>, RFC 7616 section 3.4), as the server reads them.
/// </summary>
internal sealed class SipDigestAuthorization
{
    /// <summary>Gets the username: the <c>username</c> value, or the decoded <c>username*</c> (RFC 5987) value.</summary>
    public required string UserName { get; init; }

    /// <summary>Gets the realm.</summary>
    public required string Realm { get; init; }

    /// <summary>Gets the nonce.</summary>
    public required string Nonce { get; init; }

    /// <summary>Gets the digest URI.</summary>
    public required string Uri { get; init; }

    /// <summary>Gets the response digest as sent.</summary>
    public required string Response { get; init; }

    /// <summary>Gets the algorithm value as sent, or null when absent (MD5).</summary>
    public string? AlgorithmToken { get; init; }

    /// <summary>Gets the algorithm, MD5 when absent, or null when the value names an unknown algorithm.</summary>
    public SipDigestAlgorithm? Algorithm { get; init; }

    /// <summary>Gets the client nonce, or null.</summary>
    public string? Cnonce { get; init; }

    /// <summary>Gets the opaque value, or null.</summary>
    public string? Opaque { get; init; }

    /// <summary>Gets the qop value (<c>auth</c>, <c>auth-int</c>, or another token), or null for the RFC 2069 form.</summary>
    public string? Qop { get; init; }

    /// <summary>Gets the nonce count text exactly as sent, or null.</summary>
    public string? NonceCountText { get; init; }

    /// <summary>Gets the parsed nonce count, or 0 when absent.</summary>
    public uint NonceCount { get; init; }

    /// <summary>Gets whether <c>userhash=true</c>.</summary>
    public bool UserHash { get; init; }

    /// <summary>
    /// Parses digest credentials. Returns <see cref="SipDigestAuthorizationParse.NotDigest"/> for other schemes and
    /// <see cref="SipDigestAuthorizationParse.Malformed"/> when a required parameter is missing, <c>username</c> and
    /// <c>username*</c> both appear (RFC 7616 section 3.4), <c>nc</c> is not eight hex digits, or qop is present without
    /// <c>cnonce</c> and <c>nc</c>.
    /// </summary>
    public static SipDigestAuthorizationParse TryParse(ReadOnlySpan<char> value, out SipDigestAuthorization? authorization)
    {
        authorization = null;
        var reader = new SipAuthParamReader(value);
        if (!reader.TryReadScheme(out ReadOnlySpan<char> scheme))
        {
            return SipDigestAuthorizationParse.Malformed;
        }

        if (!scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))
        {
            return SipDigestAuthorizationParse.NotDigest;
        }

        string? userName = null, userNameExtended = null, realm = null, nonce = null, uri = null, response = null;
        string? algorithmToken = null, cnonce = null, opaque = null, qop = null, nc = null;
        bool userHash = false, duplicate = false;
        while (reader.TryReadParameter(out ReadOnlySpan<char> name, out SipAuthParamValue parameter))
        {
            ref string? slot = ref Slot(name, ref userName, ref userNameExtended, ref realm, ref nonce, ref uri, ref response,
                ref algorithmToken, ref cnonce, ref opaque, ref qop, ref nc, out bool known, out bool isUserHash);
            if (isUserHash)
            {
                userHash = parameter.Raw.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (known)
            {
                duplicate |= slot is not null;
                slot ??= parameter.ToUnquotedString();
            }
        }

        if (reader.Malformed || duplicate || realm is null || nonce is null || uri is null || response is null)
        {
            return SipDigestAuthorizationParse.Malformed;
        }

        if ((userName is null) == (userNameExtended is null))
        {
            return SipDigestAuthorizationParse.Malformed;
        }

        if (userNameExtended is not null && !TryDecodeExtendedValue(userNameExtended, out userName))
        {
            return SipDigestAuthorizationParse.Malformed;
        }

        uint nonceCount = 0;
        if (qop is not null && (cnonce is null || nc is null || !SipDigest.TryParseNonceCount(nc, out nonceCount)))
        {
            return SipDigestAuthorizationParse.Malformed;
        }

        SipDigestAlgorithm? algorithm = SipDigestAlgorithm.Md5;
        if (algorithmToken is not null)
        {
            algorithm = SipDigest.TryParse(algorithmToken, out SipDigestAlgorithm parsed) ? parsed : null;
        }

        authorization = new SipDigestAuthorization
        {
            UserName = userName!,
            Realm = realm,
            Nonce = nonce,
            Uri = uri,
            Response = response,
            AlgorithmToken = algorithmToken,
            Algorithm = algorithm,
            Cnonce = cnonce,
            Opaque = opaque,
            Qop = qop,
            NonceCountText = qop is null ? null : nc,
            NonceCount = nonceCount,
            UserHash = userHash
        };
        return SipDigestAuthorizationParse.Parsed;
    }

    /// <summary>Reads the realm of digest credentials without parsing the rest, or null when it is absent or the scheme is not Digest.</summary>
    public static string? ReadRealm(ReadOnlySpan<char> value)
    {
        var reader = new SipAuthParamReader(value);
        if (!reader.TryReadScheme(out ReadOnlySpan<char> scheme) || !scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        while (reader.TryReadParameter(out ReadOnlySpan<char> name, out SipAuthParamValue parameter))
        {
            if (name.Equals("realm", StringComparison.OrdinalIgnoreCase))
            {
                return parameter.ToUnquotedString();
            }
        }

        return null;
    }

    private static ref string? Slot(
        ReadOnlySpan<char> name,
        ref string? userName, ref string? userNameExtended, ref string? realm, ref string? nonce, ref string? uri, ref string? response,
        ref string? algorithm, ref string? cnonce, ref string? opaque, ref string? qop, ref string? nc,
        out bool known, out bool isUserHash)
    {
        known = true;
        isUserHash = false;
        if (name.Equals("username", StringComparison.OrdinalIgnoreCase)) { return ref userName; }
        if (name.Equals("username*", StringComparison.OrdinalIgnoreCase)) { return ref userNameExtended; }
        if (name.Equals("realm", StringComparison.OrdinalIgnoreCase)) { return ref realm; }
        if (name.Equals("nonce", StringComparison.OrdinalIgnoreCase)) { return ref nonce; }
        if (name.Equals("uri", StringComparison.OrdinalIgnoreCase)) { return ref uri; }
        if (name.Equals("response", StringComparison.OrdinalIgnoreCase)) { return ref response; }
        if (name.Equals("algorithm", StringComparison.OrdinalIgnoreCase)) { return ref algorithm; }
        if (name.Equals("cnonce", StringComparison.OrdinalIgnoreCase)) { return ref cnonce; }
        if (name.Equals("opaque", StringComparison.OrdinalIgnoreCase)) { return ref opaque; }
        if (name.Equals("qop", StringComparison.OrdinalIgnoreCase)) { return ref qop; }
        if (name.Equals("nc", StringComparison.OrdinalIgnoreCase)) { return ref nc; }

        known = false;
        isUserHash = name.Equals("userhash", StringComparison.OrdinalIgnoreCase);
        return ref userName;
    }

    // RFC 5987 section 3.2: ext-value = charset "'" [ language ] "'" value-chars, with UTF-8 the charset digest uses.
    private static bool TryDecodeExtendedValue(string value, out string? decoded)
    {
        decoded = null;
        int first = value.IndexOf('\'');
        int second = first < 0 ? -1 : value.IndexOf('\'', first + 1);
        if (second < 0 || !value.AsSpan(0, first).Equals("UTF-8", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> encoded = value.AsSpan(second + 1);
        byte[] bytes = new byte[encoded.Length];
        int length = 0;
        for (int i = 0; i < encoded.Length; i++)
        {
            char c = encoded[i];
            if (c == '%')
            {
                if (i + 2 >= encoded.Length || !char.IsAsciiHexDigit(encoded[i + 1]) || !char.IsAsciiHexDigit(encoded[i + 2]))
                {
                    return false;
                }

                bytes[length++] = (byte)((HexValue(encoded[i + 1]) << 4) | HexValue(encoded[i + 2]));
                i += 2;
            }
            else if (c > 0x7f)
            {
                return false;
            }
            else
            {
                bytes[length++] = (byte)c;
            }
        }

        try
        {
            decoded = new UTF8Encoding(false, true).GetString(bytes, 0, length);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
    }
}

/// <summary>The outcome of parsing digest credentials.</summary>
internal enum SipDigestAuthorizationParse
{
    /// <summary>The credentials parsed.</summary>
    Parsed,

    /// <summary>The header uses another scheme.</summary>
    NotDigest,

    /// <summary>The credentials are Digest but malformed or incomplete.</summary>
    Malformed
}

/// <summary>One auth-param value: a token or a quoted string (still escaped).</summary>
internal readonly ref struct SipAuthParamValue
{
    public SipAuthParamValue(ReadOnlySpan<char> raw, bool quoted, bool escaped)
    {
        Raw = raw;
        Quoted = quoted;
        Escaped = escaped;
    }

    /// <summary>Gets the value without the surrounding quotes, with backslash escapes still in place when <see cref="Escaped"/>.</summary>
    public ReadOnlySpan<char> Raw { get; }

    /// <summary>Gets whether the value was a quoted string.</summary>
    public bool Quoted { get; }

    /// <summary>Gets whether the quoted string contains backslash escapes (quoted-pair).</summary>
    public bool Escaped { get; }

    /// <summary>Returns the value with the quotes removed and quoted-pairs resolved: unq(X) of RFC 7616 section 3.3.</summary>
    public string ToUnquotedString()
    {
        if (!Escaped)
        {
            return Raw.ToString();
        }

        var builder = new StringBuilder(Raw.Length);
        for (int i = 0; i < Raw.Length; i++)
        {
            if (Raw[i] == '\\' && i + 1 < Raw.Length)
            {
                i++;
            }

            builder.Append(Raw[i]);
        }

        return builder.ToString();
    }
}

/// <summary>
/// Reads <c>scheme param=value, param="quoted"</c> lists (RFC 3261 section 25.1 <c>challenge</c> and <c>credentials</c>;
/// RFC 7235 section 2.1), including several challenges in one value.
/// </summary>
internal ref struct SipAuthParamReader
{
    private readonly ReadOnlySpan<char> text;
    private int position;

    public SipAuthParamReader(ReadOnlySpan<char> text)
    {
        this.text = text;
    }

    /// <summary>Gets whether a syntax error was found (an unterminated quoted string, a parameter without a value).</summary>
    public bool Malformed { get; private set; }

    /// <summary>
    /// Reads the next scheme name, skipping any parameters left unread from the previous challenge.
    /// </summary>
    public bool TryReadScheme(out ReadOnlySpan<char> scheme)
    {
        // Skip what the previous challenge did not consume.
        while (TryReadParameter(out _, out _))
        {
        }

        SkipSeparators();
        int start = position;
        while (position < text.Length && IsTokenChar(text[position]))
        {
            position++;
        }

        scheme = text[start..position];
        if (scheme.IsEmpty)
        {
            if (position < text.Length)
            {
                Malformed = true;
            }

            position = text.Length;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the next parameter of the current challenge. Returns false at the end of the value or when the next token
    /// starts another challenge (a token not followed by <c>=</c>).
    /// </summary>
    public bool TryReadParameter(out ReadOnlySpan<char> name, out SipAuthParamValue value)
    {
        name = default;
        value = default;
        SkipSeparators();
        int start = position;
        int cursor = position;
        while (cursor < text.Length && IsTokenChar(text[cursor]))
        {
            cursor++;
        }

        if (cursor == start)
        {
            if (cursor < text.Length)
            {
                // A stray character: give up on the rest of the value.
                Malformed = true;
                position = text.Length;
            }

            return false;
        }

        int nameEnd = cursor;
        while (cursor < text.Length && IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }

        if (cursor >= text.Length || text[cursor] != '=')
        {
            // The next scheme of a multi-challenge value; leave it for TryReadScheme.
            return false;
        }

        name = text[start..nameEnd];
        cursor++;
        while (cursor < text.Length && IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }

        if (cursor < text.Length && text[cursor] == '"')
        {
            int valueStart = ++cursor;
            bool escaped = false;
            while (cursor < text.Length && text[cursor] != '"')
            {
                if (text[cursor] == '\\')
                {
                    escaped = true;
                    cursor++;
                }

                cursor++;
            }

            if (cursor >= text.Length)
            {
                Malformed = true;
                position = text.Length;
                return false;
            }

            value = new SipAuthParamValue(text[valueStart..cursor], quoted: true, escaped);
            position = cursor + 1;
            return true;
        }

        // A token. Tolerate characters outside the token set (a bare nonce with '/' or '='): read to the next separator.
        int tokenStart = cursor;
        while (cursor < text.Length && text[cursor] != ',' && !IsWhiteSpace(text[cursor]))
        {
            cursor++;
        }

        if (cursor == tokenStart)
        {
            Malformed = true;
            position = text.Length;
            return false;
        }

        value = new SipAuthParamValue(text[tokenStart..cursor], quoted: false, escaped: false);
        position = cursor;
        return true;
    }

    private void SkipSeparators()
    {
        while (position < text.Length && (text[position] == ',' || IsWhiteSpace(text[position])))
        {
            position++;
        }
    }

    private static bool IsWhiteSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

    // RFC 3261 section 25.1: token = 1*(alphanum / "-" / "." / "!" / "%" / "*" / "_" / "+" / "`" / "'" / "~").
    internal static bool IsTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '!' or '%' or '*' or '_' or '+' or '`' or '\'' or '~';
}

/// <summary>Writes auth-param values.</summary>
internal static class SipAuthParamWriter
{
    /// <summary>Appends <paramref name="value"/> as a quoted string, escaping <c>"</c> and <c>\</c> (RFC 3261 section 25.1 quoted-pair).</summary>
    public static void AppendQuoted(StringBuilder builder, ReadOnlySpan<char> value)
    {
        builder.Append('"');
        foreach (char c in value)
        {
            if (c is '"' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        builder.Append('"');
    }
}

/// <summary>
/// Masks the secrets in digest header values for traces: <c>response</c>, <c>cnonce</c>,
/// <c>nonce</c>, <c>nextnonce</c>, and <c>rspauth</c> become <c>***</c>; <c>username</c>, <c>realm</c>, <c>uri</c>,
/// <c>algorithm</c>, and the other parameters stay. Credentials of other schemes are masked whole.
/// </summary>
internal static class SipDigestRedaction
{
    /// <summary>The mask written in place of a secret.</summary>
    public const string Mask = "***";

    /// <summary>
    /// Returns <paramref name="value"/> (an <c>Authorization</c>, <c>Proxy-Authorization</c>, <c>WWW-Authenticate</c>,
    /// <c>Proxy-Authenticate</c>, or <c>Authentication-Info</c> value) with its secrets masked.
    /// </summary>
    public static string Redact(ReadOnlySpan<char> value)
    {
        var builder = new StringBuilder(value.Length);
        var reader = new SipAuthParamReader(value);

        // Authentication-Info has no scheme: its value starts with a parameter.
        bool first = true;
        while (true)
        {
            if (!first || !StartsWithParameter(value))
            {
                if (!reader.TryReadScheme(out ReadOnlySpan<char> scheme))
                {
                    break;
                }

                if (!first)
                {
                    builder.Append(", ");
                }

                builder.Append(scheme);
                if (!scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))
                {
                    // Basic, Bearer, or anything else: the rest of the value may be secret (a token68 is not a
                    // parameter list), so nothing after the scheme name is shown.
                    builder.Append(' ').Append(Mask);
                    break;
                }

                builder.Append(' ');
            }

            bool firstParameter = true;
            while (reader.TryReadParameter(out ReadOnlySpan<char> name, out SipAuthParamValue parameter))
            {
                builder.Append(firstParameter ? "" : ", ").Append(name).Append('=');
                firstParameter = false;
                bool secret = name.Equals("response", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("cnonce", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("nonce", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("nextnonce", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("rspauth", StringComparison.OrdinalIgnoreCase);
                ReadOnlySpan<char> shown = secret ? Mask : parameter.Raw;
                if (parameter.Quoted)
                {
                    builder.Append('"').Append(shown).Append('"');
                }
                else
                {
                    builder.Append(shown);
                }
            }

            first = false;
            if (reader.Malformed)
            {
                builder.Append(firstParameter ? "" : ", ").Append(Mask);
                break;
            }
        }

        return builder.ToString();
    }

    private static bool StartsWithParameter(ReadOnlySpan<char> value)
    {
        value = value.TrimStart();
        int i = 0;
        while (i < value.Length && SipAuthParamReader.IsTokenChar(value[i]))
        {
            i++;
        }

        value = value[i..].TrimStart();
        return i > 0 && !value.IsEmpty && value[0] == '=';
    }
}
