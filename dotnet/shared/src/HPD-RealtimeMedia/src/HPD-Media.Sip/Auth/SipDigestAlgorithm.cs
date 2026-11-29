#nullable enable

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// A digest authentication algorithm (RFC 7616 section 3.3, RFC 8760 section 2.1): the hash function and whether A1 is
/// the session variant (<c>-sess</c>, RFC 7616 section 3.4.2).
/// </summary>
public enum SipDigestAlgorithm
{
    /// <summary><c>MD5</c>: the RFC 3261 default, assumed when a challenge carries no <c>algorithm</c>.</summary>
    Md5 = 0,

    /// <summary><c>MD5-sess</c>: MD5 with A1 = H(H(username:realm:password):nonce:cnonce).</summary>
    Md5Sess = 1,

    /// <summary><c>SHA-256</c> (RFC 7616, RFC 8760).</summary>
    Sha256 = 2,

    /// <summary><c>SHA-256-sess</c>: SHA-256 with the session A1.</summary>
    Sha256Sess = 3,

    /// <summary><c>SHA-512-256</c>: SHA-512/256 as FIPS 180-4 defines it (not SHA-512 truncated).</summary>
    Sha512_256 = 4,

    /// <summary><c>SHA-512-256-sess</c>: SHA-512/256 with the session A1.</summary>
    Sha512_256Sess = 5
}

/// <summary>
/// The digest computations of RFC 7616 section 3.4 over the algorithms of <see cref="SipDigestAlgorithm"/>: H, KD, A1
/// (plain and session), A2 (<c>auth</c> and <c>auth-int</c>), the response with and without <c>qop</c> (RFC 2069 form),
/// and the username hash (section 3.4.4). Digests are lower-case hexadecimal (RFC 8760 section 2.2).
/// </summary>
/// <remarks>
/// Every method writes into caller-supplied spans and allocates nothing: the colon-joined input is encoded as UTF-8 into
/// stack memory, or a pooled array when it is long, and hashed in one call. MD5 and SHA-256 come from
/// <see cref="System.Security.Cryptography"/>; SHA-512/256 from <see cref="Sha512Slash256"/>.
/// </remarks>
internal static class SipDigest
{
    /// <summary>The longest hash any supported algorithm produces, in bytes.</summary>
    public const int MaxHashLength = 32;

    /// <summary>The longest hexadecimal digest any supported algorithm produces, in characters.</summary>
    public const int MaxHexLength = MaxHashLength * 2;

    /// <summary>The length of a nonce count (<c>nc</c>): exactly eight hexadecimal digits (RFC 7616 section 3.5).</summary>
    public const int NonceCountLength = 8;

    private const int StackLimit = 512;

    /// <summary>Gets the IANA name of <paramref name="algorithm"/> as it appears in the <c>algorithm</c> parameter.</summary>
    public static string GetName(SipDigestAlgorithm algorithm) => algorithm switch
    {
        SipDigestAlgorithm.Md5 => "MD5",
        SipDigestAlgorithm.Md5Sess => "MD5-sess",
        SipDigestAlgorithm.Sha256 => "SHA-256",
        SipDigestAlgorithm.Sha256Sess => "SHA-256-sess",
        SipDigestAlgorithm.Sha512_256 => "SHA-512-256",
        SipDigestAlgorithm.Sha512_256Sess => "SHA-512-256-sess",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown digest algorithm.")
    };

    /// <summary>
    /// Parses an <c>algorithm</c> parameter value. Names compare without regard to case: peers send <c>md5</c>
    /// (Cisco phones, some Asterisk versions) as well as <c>MD5</c>.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> name, out SipDigestAlgorithm algorithm)
    {
        for (SipDigestAlgorithm candidate = SipDigestAlgorithm.Md5; candidate <= SipDigestAlgorithm.Sha512_256Sess; candidate++)
        {
            if (name.Equals(GetName(candidate), StringComparison.OrdinalIgnoreCase))
            {
                algorithm = candidate;
                return true;
            }
        }

        algorithm = default;
        return false;
    }

    /// <summary>Gets whether <paramref name="algorithm"/> is defined.</summary>
    public static bool IsDefined(SipDigestAlgorithm algorithm) =>
        algorithm is >= SipDigestAlgorithm.Md5 and <= SipDigestAlgorithm.Sha512_256Sess;

    /// <summary>Gets whether <paramref name="algorithm"/> is a session (<c>-sess</c>) variant.</summary>
    public static bool IsSession(SipDigestAlgorithm algorithm) =>
        algorithm is SipDigestAlgorithm.Md5Sess or SipDigestAlgorithm.Sha256Sess or SipDigestAlgorithm.Sha512_256Sess;

    /// <summary>Gets the non-session algorithm with the same hash function.</summary>
    public static SipDigestAlgorithm GetBase(SipDigestAlgorithm algorithm) => algorithm switch
    {
        SipDigestAlgorithm.Md5Sess => SipDigestAlgorithm.Md5,
        SipDigestAlgorithm.Sha256Sess => SipDigestAlgorithm.Sha256,
        SipDigestAlgorithm.Sha512_256Sess => SipDigestAlgorithm.Sha512_256,
        _ => algorithm
    };

    /// <summary>Gets the hash length of <paramref name="algorithm"/> in bytes (16 for MD5, 32 otherwise).</summary>
    public static int GetHashLength(SipDigestAlgorithm algorithm) =>
        GetBase(algorithm) == SipDigestAlgorithm.Md5 ? 16 : 32;

    /// <summary>Gets the length of the hexadecimal digest of <paramref name="algorithm"/> in characters.</summary>
    public static int GetHexLength(SipDigestAlgorithm algorithm) => GetHashLength(algorithm) * 2;

    /// <summary>H(data): hashes <paramref name="data"/> into <paramref name="destination"/>.</summary>
    /// <returns>The number of bytes written.</returns>
    public static int Hash(SipDigestAlgorithm algorithm, ReadOnlySpan<byte> data, Span<byte> destination) =>
        GetBase(algorithm) switch
        {
            SipDigestAlgorithm.Md5 => MD5.HashData(data, destination),
            SipDigestAlgorithm.Sha256 => SHA256.HashData(data, destination),
            SipDigestAlgorithm.Sha512_256 => Sha512Slash256.HashData(data, destination),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown digest algorithm.")
        };

    /// <summary>H(data) as lower-case hexadecimal, written into <paramref name="destination"/>.</summary>
    /// <returns>The number of characters written.</returns>
    public static int HashHex(SipDigestAlgorithm algorithm, ReadOnlySpan<byte> data, Span<char> destination)
    {
        Span<byte> hash = stackalloc byte[MaxHashLength];
        int length = Hash(algorithm, data, hash);
        return WriteHex(hash[..length], destination);
    }

    /// <summary>
    /// H(A1) for the plain variant, or the base hash H(username:realm:password) that the session variant builds on
    /// (RFC 7616 section 3.4.2). This is the value credential stores keep as "HA1".
    /// </summary>
    public static int ComputeBaseHa1(
        SipDigestAlgorithm algorithm, ReadOnlySpan<char> userName, ReadOnlySpan<char> realm, ReadOnlySpan<char> password, Span<char> destination) =>
        HashJoined(algorithm, destination, userName, realm, password);

    /// <summary>
    /// H(A1) as the response uses it: <paramref name="baseHa1"/> for the plain variants, and
    /// H(baseHa1:nonce:cnonce) for the session variants (RFC 7616 section 3.4.2).
    /// </summary>
    public static int ComputeHa1(
        SipDigestAlgorithm algorithm, ReadOnlySpan<char> baseHa1, ReadOnlySpan<char> nonce, ReadOnlySpan<char> cnonce, Span<char> destination)
    {
        if (!IsSession(algorithm))
        {
            baseHa1.CopyTo(destination);
            return baseHa1.Length;
        }

        return HashJoined(algorithm, destination, baseHa1, nonce, cnonce);
    }

    /// <summary>
    /// The request digest (RFC 7616 section 3.4.1; RFC 2069 form when <paramref name="qop"/> is empty):
    /// KD(H(A1), nonce:nc:cnonce:qop:H(A2)) with qop, KD(H(A1), nonce:H(A2)) without. A2 is method:uri, or
    /// method:uri:H(entity-body) for <c>auth-int</c> (section 3.4.3).
    /// </summary>
    /// <param name="algorithm">The algorithm.</param>
    /// <param name="ha1">H(A1) from <see cref="ComputeHa1"/>.</param>
    /// <param name="nonce">The server nonce, unquoted.</param>
    /// <param name="nonceCount">The <c>nc</c> value exactly as sent; ignored without qop.</param>
    /// <param name="cnonce">The client nonce, unquoted; ignored without qop.</param>
    /// <param name="qop"><c>auth</c>, <c>auth-int</c>, or empty for the RFC 2069 form.</param>
    /// <param name="method">The request method (for responses, <c>rspauth</c>, the empty string).</param>
    /// <param name="uri">The digest URI.</param>
    /// <param name="body">The entity body; used only for <c>auth-int</c>. An empty body hashes the empty string (RFC 8760 section 2.6 item 7).</param>
    /// <param name="destination">Receives the lower-case hexadecimal response.</param>
    /// <returns>The number of characters written.</returns>
    public static int ComputeResponse(
        SipDigestAlgorithm algorithm,
        ReadOnlySpan<char> ha1,
        ReadOnlySpan<char> nonce,
        ReadOnlySpan<char> nonceCount,
        ReadOnlySpan<char> cnonce,
        ReadOnlySpan<char> qop,
        ReadOnlySpan<char> method,
        ReadOnlySpan<char> uri,
        ReadOnlySpan<byte> body,
        Span<char> destination)
    {
        Span<char> ha2 = stackalloc char[MaxHexLength];
        int ha2Length;
        if (qop.Equals("auth-int", StringComparison.OrdinalIgnoreCase))
        {
            Span<char> bodyHash = stackalloc char[MaxHexLength];
            int bodyHashLength = HashHex(algorithm, body, bodyHash);
            ha2Length = HashJoined(algorithm, ha2, method, uri, bodyHash[..bodyHashLength]);
        }
        else
        {
            ha2Length = HashJoined(algorithm, ha2, method, uri);
        }

        return qop.IsEmpty
            ? HashJoined(algorithm, destination, ha1, nonce, ha2[..ha2Length])
            : HashJoined(algorithm, destination, ha1, nonce, nonceCount, cnonce, qop, ha2[..ha2Length]);
    }

    /// <summary>The hashed username H(username:realm) of RFC 7616 section 3.4.4.</summary>
    public static int ComputeUserHash(SipDigestAlgorithm algorithm, ReadOnlySpan<char> userName, ReadOnlySpan<char> realm, Span<char> destination) =>
        HashJoined(algorithm, destination, userName, realm);

    /// <summary>Writes <paramref name="value"/> as eight lower-case hexadecimal digits (the <c>nc</c> format).</summary>
    public static void WriteNonceCount(uint value, Span<char> destination) => value.TryFormat(destination, out _, "x8");

    /// <summary>Parses an <c>nc</c> value: exactly eight hexadecimal digits of either case.</summary>
    public static bool TryParseNonceCount(ReadOnlySpan<char> text, out uint value)
    {
        value = 0;
        if (text.Length != NonceCountLength)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return uint.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Gets whether <paramref name="text"/> is a hexadecimal digest of the length <paramref name="algorithm"/> produces.</summary>
    public static bool IsHexDigest(SipDigestAlgorithm algorithm, ReadOnlySpan<char> text)
    {
        if (text.Length != GetHexLength(algorithm))
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Compares two hexadecimal digests in time that depends only on their length, ignoring the case of the hex letters
    /// (<see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> over the lower-cased characters).
    /// </summary>
    public static bool FixedTimeHexEquals(ReadOnlySpan<char> expected, ReadOnlySpan<char> actual)
    {
        if (expected.Length != actual.Length || expected.Length > MaxHexLength)
        {
            return false;
        }

        Span<byte> left = stackalloc byte[MaxHexLength];
        Span<byte> right = stackalloc byte[MaxHexLength];
        for (int i = 0; i < expected.Length; i++)
        {
            // Setting bit 0x20 lower-cases the hex letters and leaves the digits alone. Characters that are not hex digits
            // become 0, which no hex digit equals, so they cannot alias a digit after the bit is set.
            left[i] = (byte)(expected[i] | 0x20);
            right[i] = char.IsAsciiHexDigit(actual[i]) ? (byte)(actual[i] | 0x20) : (byte)0;
        }

        return CryptographicOperations.FixedTimeEquals(left[..expected.Length], right[..expected.Length]);
    }

    /// <summary>Writes <paramref name="bytes"/> as lower-case hexadecimal.</summary>
    public static int WriteHex(ReadOnlySpan<byte> bytes, Span<char> destination)
    {
        const string Digits = "0123456789abcdef";
        if (destination.Length < bytes.Length * 2)
        {
            throw new ArgumentException("The destination is too short for the hexadecimal digest.", nameof(destination));
        }

        for (int i = 0; i < bytes.Length; i++)
        {
            destination[2 * i] = Digits[bytes[i] >> 4];
            destination[(2 * i) + 1] = Digits[bytes[i] & 0xf];
        }

        return bytes.Length * 2;
    }

    // H(p0:p1[:p2...]) as hex. The parts are joined with ':' and encoded as UTF-8 (RFC 7616 section 4; SIP is UTF-8).
    private static int HashJoined(SipDigestAlgorithm algorithm, Span<char> destination, ReadOnlySpan<char> p0, ReadOnlySpan<char> p1) =>
        HashJoined(algorithm, destination, 2, p0, p1, default, default, default, default);

    private static int HashJoined(SipDigestAlgorithm algorithm, Span<char> destination, ReadOnlySpan<char> p0, ReadOnlySpan<char> p1, ReadOnlySpan<char> p2) =>
        HashJoined(algorithm, destination, 3, p0, p1, p2, default, default, default);

    private static int HashJoined(
        SipDigestAlgorithm algorithm, Span<char> destination,
        ReadOnlySpan<char> p0, ReadOnlySpan<char> p1, ReadOnlySpan<char> p2, ReadOnlySpan<char> p3, ReadOnlySpan<char> p4, ReadOnlySpan<char> p5) =>
        HashJoined(algorithm, destination, 6, p0, p1, p2, p3, p4, p5);

    private static int HashJoined(
        SipDigestAlgorithm algorithm, Span<char> destination, int count,
        ReadOnlySpan<char> p0, ReadOnlySpan<char> p1, ReadOnlySpan<char> p2, ReadOnlySpan<char> p3, ReadOnlySpan<char> p4, ReadOnlySpan<char> p5)
    {
        int length = count - 1
            + Encoding.UTF8.GetByteCount(p0) + Encoding.UTF8.GetByteCount(p1) + Encoding.UTF8.GetByteCount(p2)
            + Encoding.UTF8.GetByteCount(p3) + Encoding.UTF8.GetByteCount(p4) + Encoding.UTF8.GetByteCount(p5);
        byte[]? rented = null;
        Span<byte> buffer = length <= StackLimit ? stackalloc byte[StackLimit] : (rented = ArrayPool<byte>.Shared.Rent(length));
        try
        {
            int written = Encoding.UTF8.GetBytes(p0, buffer);
            written += Append(buffer[written..], p1);
            if (count > 2)
            {
                written += Append(buffer[written..], p2);
            }

            if (count > 3)
            {
                written += Append(buffer[written..], p3);
                written += Append(buffer[written..], p4);
                written += Append(buffer[written..], p5);
            }

            return HashHex(algorithm, buffer[..written], destination);
        }
        finally
        {
            if (rented is not null)
            {
                CryptographicOperations.ZeroMemory(rented.AsSpan(0, length));
                ArrayPool<byte>.Shared.Return(rented);
            }
            else
            {
                // The joined input can hold a password; do not leave it on the stack.
                CryptographicOperations.ZeroMemory(buffer[..Math.Min(length, buffer.Length)]);
            }
        }

        static int Append(Span<byte> target, ReadOnlySpan<char> part)
        {
            target[0] = (byte)':';
            return 1 + Encoding.UTF8.GetBytes(part, target[1..]);
        }
    }
}
