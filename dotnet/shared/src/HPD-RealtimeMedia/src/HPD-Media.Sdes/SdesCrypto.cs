#nullable enable

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Sdes;

/// <summary>
/// One key of an <c>a=crypto</c> line: the <c>inline:</c> key and salt with the optional lifetime
/// and master key identifier (RFC 4568 section 6.1).
/// </summary>
/// <param name="Key">
/// The master key. For a suite this library does not implement, the whole decoded
/// <c>key||salt</c> value, since its split is unknown.
/// </param>
/// <param name="Salt">The master salt; empty for a suite this library does not implement.</param>
/// <param name="Lifetime">The master key lifetime in packets, or null when the line gives none (the RFC 3711 maxima apply).</param>
/// <param name="Mki">The master key identifier, big-endian in its signaled length, or empty when the line gives none.</param>
public readonly record struct SdesKeyParameter(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Salt, ulong? Lifetime, ReadOnlyMemory<byte> Mki);

/// <summary>
/// One parsed <c>a=crypto</c> attribute (RFC 4568 section 9.1):
/// <c>tag 1*WSP crypto-suite 1*WSP key-params *(1*WSP session-param)</c>.
/// </summary>
/// <param name="Tag">The tag that pairs an answer line with the offered line, 1 to 999,999,999.</param>
/// <param name="SuiteName">The suite name as it appeared on the line.</param>
/// <param name="Suite">The suite, or null for one this library does not implement.</param>
/// <param name="Keys">The keys; more than one only with MKIs. A line with several keys is not usable (decision 16).</param>
/// <param name="SessionParameters">The session parameters as written, such as <c>WSH=128</c> or <c>UNENCRYPTED_SRTCP</c>.</param>
public sealed record SdesCryptoAttribute(
    int Tag,
    string SuiteName,
    SdesCryptoSuite? Suite,
    IReadOnlyList<SdesKeyParameter> Keys,
    IReadOnlyList<string> SessionParameters);

/// <summary>
/// Identifies why an <c>a=crypto</c> value failed to parse.
/// </summary>
public enum SdesParseError
{
    /// <summary>The value parsed.</summary>
    None = 0,

    /// <summary>A missing field, an invalid character, or a malformed key parameter.</summary>
    Syntax = 1,

    /// <summary>The tag is not 1-9 digits, or is zero.</summary>
    Tag = 2,

    /// <summary>A key method other than <c>inline</c>.</summary>
    KeyMethod = 3,

    /// <summary>The key and salt are not valid base64.</summary>
    Base64 = 4,

    /// <summary>The decoded key and salt are not exactly the suite's key length plus salt length.</summary>
    KeyLength = 5,

    /// <summary>The lifetime is not <c>2^n</c> with n at most 48, or a decimal from 1 to 2^48, or appears twice.</summary>
    Lifetime = 6,

    /// <summary>
    /// The MKI is not <c>value:length</c> with a length of 1-128 bytes that holds the value, appears
    /// twice, or is missing or of differing lengths on a line with several keys.
    /// </summary>
    Mki = 7
}

/// <summary>
/// SDP security descriptions for media streams (SDES, RFC 4568): parses and formats
/// <c>a=crypto</c> values, generates keys, selects usable lines, and turns a local and a remote line
/// into <see cref="SrtpProtectionMaterial"/>.
/// </summary>
/// <remarks>
/// SDES keys travel in the SDP itself, so they are only as confidential as the signaling: use SDES
/// over SIP with TLS. All members are thread-safe.
/// </remarks>
public static class SdesCrypto
{
    /// <summary>The SDP attribute name, <c>crypto</c>.</summary>
    public const string AttributeName = "crypto";

    /// <summary>The largest lifetime the line can signal, 2^48 packets (RFC 4568 section 9.2, RFC 3711 section 9.2).</summary>
    public const ulong MaximumLifetime = 1UL << 48;

    /// <summary>The longest MKI in bytes (RFC 4568 section 9.2).</summary>
    public const int MaximumMkiLength = 128;

    /// <summary>The smallest replay window an answerer accepts in a <c>WSH</c> session parameter (RFC 4568 section 6.3.7).</summary>
    public const int MinimumWindowSizeHint = 64;

    private const string InlineMethod = "inline";
    private const int MaximumTag = 999_999_999;

    /// <summary>
    /// Parses an <c>a=crypto</c> attribute value (the text after <c>a=crypto:</c>). Fields may be
    /// separated by several spaces or tabs; base64 may omit its padding; the lifetime and MKI may
    /// come in either order (one with a <c>:</c> is the MKI). Unknown suites parse with
    /// <see cref="SdesCryptoAttribute.Suite"/> null so an answerer can skip them.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> value, out SdesCryptoAttribute? attribute, out SdesParseError error)
    {
        attribute = null;
        ReadOnlySpan<char> rest = value;

        // Tag.
        if (!TryTakeToken(ref rest, out ReadOnlySpan<char> tagText))
        {
            error = SdesParseError.Syntax;
            return false;
        }

        if (!TryParseTag(tagText, out int tag))
        {
            error = SdesParseError.Tag;
            return false;
        }

        // Crypto suite: 1*(ALPHA / DIGIT / "_").
        if (!TryTakeToken(ref rest, out ReadOnlySpan<char> suiteText) || !IsSuiteToken(suiteText))
        {
            error = SdesParseError.Syntax;
            return false;
        }

        SdesCryptoSuite? suite = SdesCryptoSuites.TryParse(suiteText, out SdesCryptoSuite parsedSuite) ? parsedSuite : null;

        // Key parameters.
        if (!TryTakeToken(ref rest, out ReadOnlySpan<char> keysText))
        {
            error = SdesParseError.Syntax;
            return false;
        }

        var keys = new List<SdesKeyParameter>(1);
        while (true)
        {
            int separator = keysText.IndexOf(';');
            ReadOnlySpan<char> keyText = separator < 0 ? keysText : keysText[..separator];
            error = TryParseKey(keyText, suite, out SdesKeyParameter key);
            if (error != SdesParseError.None)
            {
                return false;
            }

            keys.Add(key);
            if (separator < 0)
            {
                break;
            }

            keysText = keysText[(separator + 1)..];
        }

        // RFC 4568 section 6.1: with several keys every key carries an MKI, all of one length.
        if (keys.Count > 1)
        {
            int mkiLength = keys[0].Mki.Length;
            foreach (SdesKeyParameter key in keys)
            {
                if (key.Mki.Length == 0 || key.Mki.Length != mkiLength)
                {
                    error = SdesParseError.Mki;
                    return false;
                }
            }
        }

        // Session parameters: tokens separated by whitespace.
        var sessionParameters = new List<string>();
        while (TryTakeToken(ref rest, out ReadOnlySpan<char> parameter))
        {
            if (!IsVisibleText(parameter))
            {
                error = SdesParseError.Syntax;
                return false;
            }

            sessionParameters.Add(parameter.ToString());
        }

        attribute = new SdesCryptoAttribute(tag, suiteText.ToString(), suite, keys.ToArray(), sessionParameters.ToArray());
        error = SdesParseError.None;
        return true;
    }

    /// <summary>
    /// Formats an attribute value (without <c>a=crypto:</c>): the suite name, base64 with padding,
    /// a lifetime as <c>2^n</c> when it is a power of two and as a decimal otherwise, and an MKI as
    /// <c>value:length</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The attribute does not describe a valid line.</exception>
    public static string Format(SdesCryptoAttribute attribute)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        if (attribute.Tag is < 1 or > MaximumTag)
        {
            throw new ArgumentException("The tag must be 1 to 999999999.", nameof(attribute));
        }

        if (string.IsNullOrEmpty(attribute.SuiteName) || !IsSuiteToken(attribute.SuiteName))
        {
            throw new ArgumentException("The suite name must be letters, digits, and underscores.", nameof(attribute));
        }

        if (attribute.Keys is null || attribute.Keys.Count == 0)
        {
            throw new ArgumentException("A crypto line needs at least one key.", nameof(attribute));
        }

        var builder = new StringBuilder(96);
        builder.Append(attribute.Tag.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(attribute.SuiteName).Append(' ');
        for (int i = 0; i < attribute.Keys.Count; i++)
        {
            SdesKeyParameter key = attribute.Keys[i];
            ValidateKeyForFormat(attribute, key);
            if (i > 0)
            {
                builder.Append(';');
            }

            byte[] keySalt = new byte[key.Key.Length + key.Salt.Length];
            key.Key.Span.CopyTo(keySalt);
            key.Salt.Span.CopyTo(keySalt.AsSpan(key.Key.Length));
            builder.Append(InlineMethod).Append(':').Append(Convert.ToBase64String(keySalt));
            CryptographicOperations.ZeroMemory(keySalt);

            if (key.Lifetime is { } lifetime)
            {
                builder.Append('|');
                if (BitOperations.IsPow2(lifetime))
                {
                    builder.Append("2^").Append(BitOperations.Log2(lifetime).ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    builder.Append(lifetime.ToString(CultureInfo.InvariantCulture));
                }
            }

            if (key.Mki.Length > 0)
            {
                var mkiValue = new BigInteger(key.Mki.Span, isUnsigned: true, isBigEndian: true);
                builder.Append('|')
                    .Append(mkiValue.ToString(CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(key.Mki.Length.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (attribute.SessionParameters is not null)
        {
            foreach (string parameter in attribute.SessionParameters)
            {
                if (string.IsNullOrEmpty(parameter) || !IsVisibleText(parameter))
                {
                    throw new ArgumentException("A session parameter must be visible text without whitespace.", nameof(attribute));
                }

                builder.Append(' ').Append(parameter);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Generates a fresh key and salt for a suite from the operating system's cryptographically
    /// secure random number generator, without a lifetime or MKI.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined suite.</exception>
    public static SdesKeyParameter Generate(SdesCryptoSuite suite)
    {
        byte[] key = RandomNumberGenerator.GetBytes(SdesCryptoSuites.GetKeyLength(suite));
        byte[] salt = RandomNumberGenerator.GetBytes(SdesCryptoSuites.GetSaltLength(suite));
        return new SdesKeyParameter(key, salt, Lifetime: null, Mki: ReadOnlyMemory<byte>.Empty);
    }

    /// <summary>
    /// Reads the media-level <c>a=crypto</c> attributes of a media section in order. Lines that do
    /// not parse are skipped, as RFC 4568 section 7.1.1 has an answerer ignore lines it does not
    /// understand.
    /// </summary>
    public static IReadOnlyList<SdesCryptoAttribute> Read(in SdpMediaSection media)
    {
        ReadOnlySpan<SdpAttribute> attributes = media.Attributes.Span;
        List<SdesCryptoAttribute>? result = null;
        foreach (SdpAttribute sdpAttribute in attributes)
        {
            if (!string.Equals(sdpAttribute.Name, AttributeName, StringComparison.OrdinalIgnoreCase) || sdpAttribute.Value is null)
            {
                continue;
            }

            if (TryParse(sdpAttribute.Value, out SdesCryptoAttribute? parsed, out _))
            {
                (result ??= []).Add(parsed!);
            }
        }

        return result is null ? Array.Empty<SdesCryptoAttribute>() : result.ToArray();
    }

    /// <summary>
    /// Gets a value indicating whether a line can key SRTP here: its suite is implemented and in
    /// <paramref name="accepted"/>; it has exactly one key of the suite's lengths with a valid
    /// lifetime and MKI; and its only session parameters are <c>WSH=n</c> with n of at least 64.
    /// Lines with <c>KDR</c>, <c>UNENCRYPTED_SRTP</c>, <c>UNENCRYPTED_SRTCP</c>,
    /// <c>UNAUTHENTICATED_SRTP</c>, <c>FEC_ORDER</c>, <c>FEC_KEY</c>, any unknown parameter, or several
    /// keys are not usable (RFC 4568 sections 6.3 and 7.1.2: an answerer must not accept a line
    /// whose parameters it does not support).
    /// </summary>
    public static bool IsUsable(SdesCryptoAttribute attribute, ReadOnlySpan<SdesCryptoSuite> accepted)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        if (attribute.Suite is not { } suite || !SdesCryptoSuites.IsDefined(suite) || !accepted.Contains(suite))
        {
            return false;
        }

        if (attribute.Keys is not { Count: 1 } || !IsValidKey(attribute.Keys[0], suite))
        {
            return false;
        }

        if (attribute.SessionParameters is not null)
        {
            foreach (string parameter in attribute.SessionParameters)
            {
                if (!IsSupportedSessionParameter(parameter))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Creates SRTP protection material from the local line (our key: outbound) and the remote line
    /// (the peer's key: inbound). Each direction keeps its own MKI and lifetime, so the result needs
    /// <c>AllowMki</c> when either line carries an MKI.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The lines name different or unimplemented suites, or either does not have exactly one valid key.
    /// </exception>
    public static SrtpProtectionMaterial CreateMaterial(SdesCryptoAttribute local, SdesCryptoAttribute remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        if (local.Suite is not { } suite || !SdesCryptoSuites.IsDefined(suite))
        {
            throw new ArgumentException("The local crypto line does not name an implemented suite.", nameof(local));
        }

        if (remote.Suite != suite)
        {
            throw new ArgumentException("The remote crypto line names a different suite than the local line.", nameof(remote));
        }

        if (local.Keys is not { Count: 1 } || !IsValidKey(local.Keys[0], suite))
        {
            throw new ArgumentException("The local crypto line must have exactly one valid key.", nameof(local));
        }

        if (remote.Keys is not { Count: 1 } || !IsValidKey(remote.Keys[0], suite))
        {
            throw new ArgumentException("The remote crypto line must have exactly one valid key.", nameof(remote));
        }

        SdesKeyParameter outbound = local.Keys[0];
        SdesKeyParameter inbound = remote.Keys[0];
        return new SrtpProtectionMaterial
        {
            Profile = SdesCryptoSuites.GetProfile(suite),
            OutboundMasterKey = outbound.Key.ToArray(),
            OutboundMasterSalt = outbound.Salt.ToArray(),
            OutboundMki = outbound.Mki.ToArray(),
            OutboundKeyLifetime = outbound.Lifetime,
            InboundMasterKey = inbound.Key.ToArray(),
            InboundMasterSalt = inbound.Salt.ToArray(),
            InboundMki = inbound.Mki.ToArray(),
            InboundKeyLifetime = inbound.Lifetime
        };
    }

    private static SdesParseError TryParseKey(ReadOnlySpan<char> text, SdesCryptoSuite? suite, out SdesKeyParameter key)
    {
        key = default;
        int colon = text.IndexOf(':');
        if (colon <= 0)
        {
            return SdesParseError.Syntax;
        }

        // RFC 4568 section 9.1 defines only "inline" (key-method tokens compare exactly).
        if (!text[..colon].SequenceEqual(InlineMethod))
        {
            return SdesParseError.KeyMethod;
        }

        ReadOnlySpan<char> info = text[(colon + 1)..];
        int pipe = info.IndexOf('|');
        ReadOnlySpan<char> keySaltText = pipe < 0 ? info : info[..pipe];
        ReadOnlySpan<char> optional = pipe < 0 ? ReadOnlySpan<char>.Empty : info[(pipe + 1)..];
        if (keySaltText.IsEmpty)
        {
            return SdesParseError.Base64;
        }

        if (!TryDecodeBase64(keySaltText, out byte[]? keySalt))
        {
            return SdesParseError.Base64;
        }

        ReadOnlyMemory<byte> keyBytes;
        ReadOnlyMemory<byte> saltBytes;
        if (suite is { } known)
        {
            int keyLength = SdesCryptoSuites.GetKeyLength(known);
            int saltLength = SdesCryptoSuites.GetSaltLength(known);
            if (keySalt!.Length != keyLength + saltLength)
            {
                CryptographicOperations.ZeroMemory(keySalt);
                return SdesParseError.KeyLength;
            }

            keyBytes = keySalt.AsMemory(0, keyLength);
            saltBytes = keySalt.AsMemory(keyLength, saltLength);
        }
        else
        {
            keyBytes = keySalt;
            saltBytes = ReadOnlyMemory<byte>.Empty;
        }

        ulong? lifetime = null;
        ReadOnlyMemory<byte> mki = ReadOnlyMemory<byte>.Empty;
        bool hasMki = false;
        int fields = 0;
        while (pipe >= 0)
        {
            if (++fields > 2)
            {
                return SdesParseError.Syntax;
            }

            pipe = optional.IndexOf('|');
            ReadOnlySpan<char> field = pipe < 0 ? optional : optional[..pipe];
            optional = pipe < 0 ? ReadOnlySpan<char>.Empty : optional[(pipe + 1)..];
            if (field.IndexOf(':') >= 0)
            {
                if (hasMki || !TryParseMki(field, out byte[]? mkiBytes))
                {
                    return SdesParseError.Mki;
                }

                mki = mkiBytes;
                hasMki = true;
            }
            else
            {
                if (lifetime is not null || !TryParseLifetime(field, out ulong parsedLifetime))
                {
                    return SdesParseError.Lifetime;
                }

                lifetime = parsedLifetime;
            }
        }

        key = new SdesKeyParameter(keyBytes, saltBytes, lifetime, mki);
        return SdesParseError.None;
    }

    private static bool TryParseTag(ReadOnlySpan<char> text, out int tag)
    {
        tag = 0;
        if (text.IsEmpty || text.Length > 9 || !IsDigits(text))
        {
            return false;
        }

        tag = int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        return tag > 0;
    }

    // RFC 4568 section 9.2: lifetime = ["2^"] 1*(DIGIT); at most 2^48.
    private static bool TryParseLifetime(ReadOnlySpan<char> text, out ulong lifetime)
    {
        lifetime = 0;
        if (text.StartsWith("2^"))
        {
            ReadOnlySpan<char> exponentText = text[2..];
            if (exponentText.IsEmpty || exponentText.Length > 2 || !IsDigits(exponentText))
            {
                return false;
            }

            int exponent = int.Parse(exponentText, NumberStyles.None, CultureInfo.InvariantCulture);
            if (exponent > 48)
            {
                return false;
            }

            lifetime = 1UL << exponent;
            return true;
        }

        if (text.IsEmpty || text.Length > 15 || !IsDigits(text) ||
            !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            return false;
        }

        lifetime = value;
        return value is > 0 and <= MaximumLifetime;
    }

    // RFC 4568 section 9.2: mki = mki-value ":" mki-length; mki-value = 1*DIGIT; mki-length = 1*3DIGIT (1-128).
    private static bool TryParseMki(ReadOnlySpan<char> text, out byte[]? mki)
    {
        mki = null;
        int colon = text.IndexOf(':');
        ReadOnlySpan<char> valueText = text[..colon];
        ReadOnlySpan<char> lengthText = text[(colon + 1)..];
        if (valueText.IsEmpty || !IsDigits(valueText) ||
            lengthText.IsEmpty || lengthText.Length > 3 || !IsDigits(lengthText))
        {
            return false;
        }

        int length = int.Parse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture);
        if (length is < 1 or > MaximumMkiLength)
        {
            return false;
        }

        BigInteger value = BigInteger.Parse(valueText, NumberStyles.None, CultureInfo.InvariantCulture);
        int byteCount = value.GetByteCount(isUnsigned: true);
        if (byteCount > length)
        {
            return false;
        }

        mki = new byte[length];
        return value.TryWriteBytes(mki.AsSpan(length - byteCount), out _, isUnsigned: true, isBigEndian: true);
    }

    private static bool TryDecodeBase64(ReadOnlySpan<char> text, out byte[]? bytes)
    {
        bytes = null;
        foreach (char c in text)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
            {
                return false;
            }
        }

        int padding = (4 - (text.Length % 4)) % 4;
        if (padding == 3)
        {
            return false;
        }

        Span<char> padded = text.Length + padding <= 512 ? stackalloc char[text.Length + padding] : new char[text.Length + padding];
        text.CopyTo(padded);
        padded[text.Length..].Fill('=');
        byte[] buffer = new byte[(padded.Length / 4) * 3];
        if (!Convert.TryFromBase64Chars(padded, buffer, out int written))
        {
            return false;
        }

        bytes = written == buffer.Length ? buffer : buffer[..written];
        return true;
    }

    private static bool IsSupportedSessionParameter(string parameter)
    {
        // RFC 4568 section 6.3.7: WSH=n, a replay window hint of at least 64 packets. Every other
        // parameter changes the SRTP transform in ways the protector does not implement.
        ReadOnlySpan<char> text = parameter;
        if (!text.StartsWith("WSH=", StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> number = text[4..];
        return !number.IsEmpty &&
            IsDigits(number) &&
            (number.Length > 9 || int.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture) >= MinimumWindowSizeHint);
    }

    private static bool IsValidKey(SdesKeyParameter key, SdesCryptoSuite suite)
    {
        return key.Key.Length == SdesCryptoSuites.GetKeyLength(suite) &&
            key.Salt.Length == SdesCryptoSuites.GetSaltLength(suite) &&
            key.Lifetime is null or (> 0 and <= MaximumLifetime) &&
            key.Mki.Length <= MaximumMkiLength;
    }

    private static void ValidateKeyForFormat(SdesCryptoAttribute attribute, SdesKeyParameter key)
    {
        if (attribute.Suite is { } suite && SdesCryptoSuites.IsDefined(suite) &&
            (key.Key.Length != SdesCryptoSuites.GetKeyLength(suite) || key.Salt.Length != SdesCryptoSuites.GetSaltLength(suite)))
        {
            throw new ArgumentException("A key or salt does not have the suite's length.", nameof(attribute));
        }

        if (key.Key.Length + key.Salt.Length == 0)
        {
            throw new ArgumentException("A key needs key material.", nameof(attribute));
        }

        if (key.Lifetime is 0 or > MaximumLifetime)
        {
            throw new ArgumentException("A lifetime must be 1 to 2^48 packets.", nameof(attribute));
        }

        if (key.Mki.Length > MaximumMkiLength)
        {
            throw new ArgumentException("An MKI must be 1 to 128 bytes.", nameof(attribute));
        }

        if (attribute.Keys.Count > 1 && key.Mki.Length == 0)
        {
            throw new ArgumentException("Every key of a line with several keys needs an MKI.", nameof(attribute));
        }
    }

    // Fields are separated by 1*WSP; extra spaces or tabs are tolerated (real peers send them,
    // sipsorcery/test/unit/net/SDP/SDPSecurityDescriptionUnitTest.cs:30).
    private static bool TryTakeToken(ref ReadOnlySpan<char> rest, out ReadOnlySpan<char> token)
    {
        rest = rest.TrimStart(" \t");
        int end = rest.IndexOfAny(' ', '\t');
        if (end < 0)
        {
            token = rest;
            rest = ReadOnlySpan<char>.Empty;
            return !token.IsEmpty;
        }

        token = rest[..end];
        rest = rest[end..];
        return !token.IsEmpty;
    }

    private static bool IsSuiteToken(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsVisibleText(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c is <= ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
