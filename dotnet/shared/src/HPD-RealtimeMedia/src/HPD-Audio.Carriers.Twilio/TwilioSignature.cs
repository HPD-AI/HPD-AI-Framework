#nullable enable

using System.Security.Cryptography;
using System.Text;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>
/// Twilio's webhook signature: Base64 of an HMAC over the URL followed by each form key and value,
/// keys in ordinal order, with no separators.
/// </summary>
internal static class TwilioSignature
{
    public const string Header = "X-Twilio-Signature";
    public const string SettingsHeader = "X-Twilio-Webhooks-Signature-Settings";

    public static string Compute(string secret, string url, IReadOnlyList<KeyValuePair<string, string>> sortedForm, TwilioSignatureAlgorithm algorithm)
    {
        byte[] key = Encoding.UTF8.GetBytes(secret);
        byte[] message = Encoding.UTF8.GetBytes(Message(url, sortedForm));
        byte[] hash = algorithm == TwilioSignatureAlgorithm.HmacSha256
            ? HMACSHA256.HashData(key, message)
            : HMACSHA1.HashData(key, message);
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Checks a signature against the URL as given, then against one variant of it: an explicit port
    /// removed, or the scheme's default port added. Comparison takes constant time.
    /// </summary>
    public static bool Validate(string secret, string url, IReadOnlyList<KeyValuePair<string, string>> sortedForm, string signature, TwilioSignatureAlgorithm algorithm)
    {
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(url))
        {
            return false;
        }

        byte[] expected = Encoding.UTF8.GetBytes(signature);
        if (Matches(Compute(secret, url, sortedForm, algorithm), expected))
        {
            return true;
        }

        return TryGetPortVariant(url, out string variant) && Matches(Compute(secret, variant, sortedForm, algorithm), expected);
    }

    /// <summary>Sorts form fields by key, ordinally; false when a key repeats.</summary>
    public static bool TrySort(IEnumerable<KeyValuePair<string, string>> form, out IReadOnlyList<KeyValuePair<string, string>> sorted)
    {
        var fields = new List<KeyValuePair<string, string>>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> field in form)
        {
            ArgumentNullException.ThrowIfNull(field.Key, "form");
            if (!keys.Add(field.Key))
            {
                sorted = [];
                return false;
            }

            fields.Add(field);
        }

        fields.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        sorted = fields;
        return true;
    }

    /// <summary>
    /// Reads the algorithm from a <c>X-Twilio-Webhooks-Signature-Settings</c> value such as
    /// <c>key=...,algorithm=HMAC_SHA256</c>; no <c>algorithm</c> part means HMAC-SHA1, and any
    /// other algorithm is unknown.
    /// </summary>
    public static bool TryGetAlgorithm(string settings, out TwilioSignatureAlgorithm algorithm)
    {
        algorithm = TwilioSignatureAlgorithm.HmacSha1;
        foreach (string part in settings.Split(','))
        {
            int equals = part.IndexOf('=');
            if (equals < 0 || part[..equals].Trim() != "algorithm")
            {
                continue;
            }

            string name = part[(equals + 1)..].Trim();
            if (name.Length == 0 || name.Equals("HMAC_SHA1", StringComparison.OrdinalIgnoreCase))
            {
                algorithm = TwilioSignatureAlgorithm.HmacSha1;
                return true;
            }

            if (name.Equals("HMAC_SHA256", StringComparison.OrdinalIgnoreCase))
            {
                algorithm = TwilioSignatureAlgorithm.HmacSha256;
                return true;
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// Gets the URL with its explicit port removed, or with the scheme's default port added (443 for
    /// <c>https</c> and <c>wss</c>, else 80). The rest of the URL, including the casing of the scheme,
    /// credentials, and host, stays byte for byte.
    /// </summary>
    public static bool TryGetPortVariant(string url, out string variant)
    {
        variant = url;
        int schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return false;
        }

        int authorityStart = schemeEnd + 3;
        int authorityEnd = url.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0)
        {
            authorityEnd = url.Length;
        }

        ReadOnlySpan<char> authority = url.AsSpan(authorityStart, authorityEnd - authorityStart);
        int hostStart = authority.LastIndexOf('@') + 1;
        ReadOnlySpan<char> hostPort = authority[hostStart..];
        int bracket = hostPort.LastIndexOf(']');
        int colon = hostPort.LastIndexOf(':');
        int absoluteHostStart = authorityStart + hostStart;
        if (colon > bracket)
        {
            ReadOnlySpan<char> port = hostPort[(colon + 1)..];
            foreach (char c in port)
            {
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }
            }

            variant = string.Concat(url.AsSpan(0, absoluteHostStart + colon), url.AsSpan(authorityEnd));
            return true;
        }

        if (hostPort.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<char> scheme = url.AsSpan(0, schemeEnd);
        string defaultPort = scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            ? ":443"
            : ":80";
        variant = string.Concat(url.AsSpan(0, authorityEnd), defaultPort, url.AsSpan(authorityEnd));
        return true;
    }

    private static string Message(string url, IReadOnlyList<KeyValuePair<string, string>> sortedForm)
    {
        var message = new StringBuilder(url);
        foreach ((string key, string value) in sortedForm)
        {
            message.Append(key).Append(value);
        }

        return message.ToString();
    }

    private static bool Matches(string computed, byte[] expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(computed), expected);
}
