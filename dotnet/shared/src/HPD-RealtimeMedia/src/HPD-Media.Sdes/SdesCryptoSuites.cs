#nullable enable

using HPD.Media.Transport;

namespace HPD.Media.Sdes;

/// <summary>
/// Identifies an SDES crypto suite: the SRTP transform an <c>a=crypto</c> line keys.
/// </summary>
public enum SdesCryptoSuite
{
    /// <summary><c>AES_CM_128_HMAC_SHA1_80</c> (RFC 4568 section 6.2.1): 16-byte key, 14-byte salt, 80-bit tag.</summary>
    AesCm128HmacSha1_80 = 0,

    /// <summary><c>AES_CM_128_HMAC_SHA1_32</c> (RFC 4568 section 6.2.2): 32-bit SRTP tag, 80-bit SRTCP tag.</summary>
    AesCm128HmacSha1_32 = 1,

    /// <summary><c>AES_192_CM_HMAC_SHA1_80</c> (RFC 6188 section 5): 24-byte key, 14-byte salt.</summary>
    Aes192CmHmacSha1_80 = 2,

    /// <summary><c>AES_192_CM_HMAC_SHA1_32</c> (RFC 6188 section 5).</summary>
    Aes192CmHmacSha1_32 = 3,

    /// <summary><c>AES_256_CM_HMAC_SHA1_80</c> (RFC 6188 section 5): 32-byte key, 14-byte salt.</summary>
    Aes256CmHmacSha1_80 = 4,

    /// <summary><c>AES_256_CM_HMAC_SHA1_32</c> (RFC 6188 section 5).</summary>
    Aes256CmHmacSha1_32 = 5,

    /// <summary><c>AEAD_AES_128_GCM</c> (RFC 7714 section 14.2): 16-byte key, 12-byte salt.</summary>
    AeadAes128Gcm = 6,

    /// <summary><c>AEAD_AES_256_GCM</c> (RFC 7714 section 14.2): 32-byte key, 12-byte salt.</summary>
    AeadAes256Gcm = 7
}

/// <summary>
/// Names, key lengths, and SRTP profiles of the <see cref="SdesCryptoSuite"/> values.
/// </summary>
public static class SdesCryptoSuites
{
    /// <summary>Gets every supported suite.</summary>
    public static ReadOnlySpan<SdesCryptoSuite> All =>
    [
        SdesCryptoSuite.AesCm128HmacSha1_80,
        SdesCryptoSuite.AesCm128HmacSha1_32,
        SdesCryptoSuite.Aes192CmHmacSha1_80,
        SdesCryptoSuite.Aes192CmHmacSha1_32,
        SdesCryptoSuite.Aes256CmHmacSha1_80,
        SdesCryptoSuite.Aes256CmHmacSha1_32,
        SdesCryptoSuite.AeadAes128Gcm,
        SdesCryptoSuite.AeadAes256Gcm
    ];

    /// <summary>
    /// Parses a suite name: the RFC 4568, RFC 6188, and RFC 7714 names, and the
    /// <c>AES_CM_192_HMAC_SHA1_*</c> and <c>AES_CM_256_HMAC_SHA1_*</c> spellings some peers send
    /// (FreeSWITCH and others; SIPSorcery accepts them too,
    /// <c>sipsorcery/src/SIPSorcery/net/SDP/SDPSecurityDescription.cs:65-68</c>). Names compare
    /// without regard to case.
    /// </summary>
    /// <returns>False for any other name, including suites this library does not implement (such as <c>F8_128_HMAC_SHA1_80</c>).</returns>
    public static bool TryParse(ReadOnlySpan<char> name, out SdesCryptoSuite suite)
    {
        foreach (SdesCryptoSuite candidate in All)
        {
            if (name.Equals(GetName(candidate), StringComparison.OrdinalIgnoreCase))
            {
                suite = candidate;
                return true;
            }
        }

        if (name.Equals("AES_CM_192_HMAC_SHA1_80", StringComparison.OrdinalIgnoreCase))
        {
            suite = SdesCryptoSuite.Aes192CmHmacSha1_80;
            return true;
        }

        if (name.Equals("AES_CM_192_HMAC_SHA1_32", StringComparison.OrdinalIgnoreCase))
        {
            suite = SdesCryptoSuite.Aes192CmHmacSha1_32;
            return true;
        }

        if (name.Equals("AES_CM_256_HMAC_SHA1_80", StringComparison.OrdinalIgnoreCase))
        {
            suite = SdesCryptoSuite.Aes256CmHmacSha1_80;
            return true;
        }

        if (name.Equals("AES_CM_256_HMAC_SHA1_32", StringComparison.OrdinalIgnoreCase))
        {
            suite = SdesCryptoSuite.Aes256CmHmacSha1_32;
            return true;
        }

        suite = default;
        return false;
    }

    /// <summary>Gets the registered name of a suite (RFC 4568 section 6.2, RFC 6188 section 5, RFC 7714 section 14.2).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined suite.</exception>
    public static string GetName(SdesCryptoSuite suite)
    {
        return suite switch
        {
            SdesCryptoSuite.AesCm128HmacSha1_80 => "AES_CM_128_HMAC_SHA1_80",
            SdesCryptoSuite.AesCm128HmacSha1_32 => "AES_CM_128_HMAC_SHA1_32",
            SdesCryptoSuite.Aes192CmHmacSha1_80 => "AES_192_CM_HMAC_SHA1_80",
            SdesCryptoSuite.Aes192CmHmacSha1_32 => "AES_192_CM_HMAC_SHA1_32",
            SdesCryptoSuite.Aes256CmHmacSha1_80 => "AES_256_CM_HMAC_SHA1_80",
            SdesCryptoSuite.Aes256CmHmacSha1_32 => "AES_256_CM_HMAC_SHA1_32",
            SdesCryptoSuite.AeadAes128Gcm => "AEAD_AES_128_GCM",
            SdesCryptoSuite.AeadAes256Gcm => "AEAD_AES_256_GCM",
            _ => throw new ArgumentOutOfRangeException(nameof(suite), suite, "Unknown SDES crypto suite.")
        };
    }

    /// <summary>Gets the SRTP protection profile a suite keys.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined suite.</exception>
    public static SrtpProtectionProfile GetProfile(SdesCryptoSuite suite)
    {
        return suite switch
        {
            SdesCryptoSuite.AesCm128HmacSha1_80 => SrtpProtectionProfile.Aes128CmHmacSha1_80,
            SdesCryptoSuite.AesCm128HmacSha1_32 => SrtpProtectionProfile.Aes128CmHmacSha1_32,
            SdesCryptoSuite.Aes192CmHmacSha1_80 => SrtpProtectionProfile.Aes192CmHmacSha1_80,
            SdesCryptoSuite.Aes192CmHmacSha1_32 => SrtpProtectionProfile.Aes192CmHmacSha1_32,
            SdesCryptoSuite.Aes256CmHmacSha1_80 => SrtpProtectionProfile.Aes256CmHmacSha1_80,
            SdesCryptoSuite.Aes256CmHmacSha1_32 => SrtpProtectionProfile.Aes256CmHmacSha1_32,
            SdesCryptoSuite.AeadAes128Gcm => SrtpProtectionProfile.AeadAes128Gcm,
            SdesCryptoSuite.AeadAes256Gcm => SrtpProtectionProfile.AeadAes256Gcm,
            _ => throw new ArgumentOutOfRangeException(nameof(suite), suite, "Unknown SDES crypto suite.")
        };
    }

    /// <summary>Gets the master key length in bytes: 16, 24, or 32.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined suite.</exception>
    public static int GetKeyLength(SdesCryptoSuite suite)
    {
        return suite switch
        {
            SdesCryptoSuite.AesCm128HmacSha1_80 or SdesCryptoSuite.AesCm128HmacSha1_32 or SdesCryptoSuite.AeadAes128Gcm => 16,
            SdesCryptoSuite.Aes192CmHmacSha1_80 or SdesCryptoSuite.Aes192CmHmacSha1_32 => 24,
            SdesCryptoSuite.Aes256CmHmacSha1_80 or SdesCryptoSuite.Aes256CmHmacSha1_32 or SdesCryptoSuite.AeadAes256Gcm => 32,
            _ => throw new ArgumentOutOfRangeException(nameof(suite), suite, "Unknown SDES crypto suite.")
        };
    }

    /// <summary>Gets the master salt length in bytes: 14 for AES-CM (112 bits), 12 for AEAD AES-GCM (96 bits).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined suite.</exception>
    public static int GetSaltLength(SdesCryptoSuite suite)
    {
        return suite switch
        {
            SdesCryptoSuite.AeadAes128Gcm or SdesCryptoSuite.AeadAes256Gcm => 12,
            SdesCryptoSuite.AesCm128HmacSha1_80 or SdesCryptoSuite.AesCm128HmacSha1_32 or
                SdesCryptoSuite.Aes192CmHmacSha1_80 or SdesCryptoSuite.Aes192CmHmacSha1_32 or
                SdesCryptoSuite.Aes256CmHmacSha1_80 or SdesCryptoSuite.Aes256CmHmacSha1_32 => 14,
            _ => throw new ArgumentOutOfRangeException(nameof(suite), suite, "Unknown SDES crypto suite.")
        };
    }

    internal static bool IsDefined(SdesCryptoSuite suite) => suite is >= SdesCryptoSuite.AesCm128HmacSha1_80 and <= SdesCryptoSuite.AeadAes256Gcm;
}
