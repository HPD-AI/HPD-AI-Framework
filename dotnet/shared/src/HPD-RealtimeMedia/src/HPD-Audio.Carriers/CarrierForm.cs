#nullable enable

using System.Text;

namespace HPD.Audio.Carriers;

/// <summary>
/// Parses <c>application/x-www-form-urlencoded</c> text: fields split on <c>&amp;</c>, <c>+</c> to a
/// space, then <see cref="Uri.UnescapeDataString(string)"/>; order is kept. Malformed percent escapes,
/// invalid UTF-8, and repeated keys fail the parse, so a signature never covers a field a reader
/// might see twice.
/// </summary>
internal static class CarrierForm
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryParse(ReadOnlySpan<byte> body, out IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            fields = [];
            return false;
        }

        return TryParse(text, out fields);
    }

    public static bool TryParse(ReadOnlySpan<char> text, out IReadOnlyList<KeyValuePair<string, string>> fields)
    {
        var parsed = new List<KeyValuePair<string, string>>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        fields = parsed;
        while (!text.IsEmpty)
        {
            int end = text.IndexOf('&');
            ReadOnlySpan<char> field = end < 0 ? text : text[..end];
            text = end < 0 ? default : text[(end + 1)..];
            if (field.IsEmpty)
            {
                continue;
            }

            int equals = field.IndexOf('=');
            ReadOnlySpan<char> rawKey = equals < 0 ? field : field[..equals];
            ReadOnlySpan<char> rawValue = equals < 0 ? default : field[(equals + 1)..];
            if (!TryDecode(rawKey, out string key) || !TryDecode(rawValue, out string value) || !keys.Add(key))
            {
                fields = [];
                return false;
            }

            parsed.Add(new KeyValuePair<string, string>(key, value));
        }

        return true;
    }

    private static bool TryDecode(ReadOnlySpan<char> raw, out string decoded)
    {
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%' && (i + 2 >= raw.Length || !char.IsAsciiHexDigit(raw[i + 1]) || !char.IsAsciiHexDigit(raw[i + 2])))
            {
                decoded = string.Empty;
                return false;
            }
        }

        decoded = Uri.UnescapeDataString(raw.ToString().Replace('+', ' '));
        return true;
    }
}

/// <summary>String operations on absolute URLs, which <see cref="Uri"/> would re-escape.</summary>
internal static class CarrierUrl
{
    /// <summary>Gets the query after <c>?</c>, without a fragment; empty when there is none.</summary>
    public static ReadOnlySpan<char> GetQuery(string url)
    {
        ReadOnlySpan<char> span = url;
        int fragment = span.IndexOf('#');
        if (fragment >= 0)
        {
            span = span[..fragment];
        }

        int question = span.IndexOf('?');
        return question < 0 ? default : span[(question + 1)..];
    }

    /// <summary>Gets the path and query, from the first <c>/</c> after the authority.</summary>
    public static string GetPathAndQuery(string url)
    {
        int scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
        {
            return url;
        }

        int authorityEnd = url.IndexOfAny(['/', '?', '#'], scheme + 3);
        if (authorityEnd < 0)
        {
            return "/";
        }

        return url[authorityEnd] == '/' ? url[authorityEnd..] : "/" + url[authorityEnd..];
    }

    /// <summary>Replaces the scheme and authority with <paramref name="publicBaseUrl"/> when it is set.</summary>
    public static string ToPublic(string url, string? publicBaseUrl) =>
        publicBaseUrl is null ? url : publicBaseUrl.TrimEnd('/') + GetPathAndQuery(url);

    /// <summary>Removes the query and fragment.</summary>
    public static string WithoutQuery(string url)
    {
        int end = url.IndexOfAny(['?', '#']);
        return end < 0 ? url : url[..end];
    }

    /// <summary>Turns <c>http</c> into <c>ws</c> and <c>https</c> into <c>wss</c>; other schemes stay.</summary>
    public static string ToWebSocketScheme(string url)
    {
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "wss://" + url["https://".Length..];
        }

        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return "ws://" + url["http://".Length..];
        }

        return url;
    }

    /// <summary>Gets a value indicating whether <paramref name="url"/> is an absolute http or https URL.</summary>
    public static bool IsHttpBase(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(parsed.Query) && string.IsNullOrEmpty(parsed.Fragment);
}
