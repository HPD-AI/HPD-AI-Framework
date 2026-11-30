#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace HPD.Media.WebRTC;

/// <summary>
/// Identifies the scheme of an ICE server URL (RFC 7064 for STUN, RFC 7065 for TURN).
/// </summary>
public enum IceServerScheme
{
    /// <summary><c>stun:</c>, a STUN server reached over UDP.</summary>
    Stun = 0,

    /// <summary><c>stuns:</c>, a STUN server reached over TLS.</summary>
    Stuns = 1,

    /// <summary><c>turn:</c>, a TURN server reached over UDP or TCP.</summary>
    Turn = 2,

    /// <summary><c>turns:</c>, a TURN server reached over TLS.</summary>
    Turns = 3
}

/// <summary>
/// Identifies the transport between the client and an ICE server. For TURN it is the client-to-server
/// transport only: the relayed transport between the TURN server and peers is always UDP (RFC 5766 section 2.1).
/// </summary>
public enum IceServerTransport
{
    /// <summary>UDP, the default for <c>stun:</c> and <c>turn:</c>.</summary>
    Udp = 0,

    /// <summary>TCP, chosen with <c>turn:host?transport=tcp</c>.</summary>
    Tcp = 1,

    /// <summary>TLS over TCP, the transport of <c>turns:</c> and <c>stuns:</c>.</summary>
    Tls = 2
}

/// <summary>
/// Configures the TLS connection to a <c>turns:</c> server.
/// </summary>
/// <remarks>
/// The connection sends the URL's host name for SNI and validates the server certificate against the
/// platform's trusted roots and that host name. Set <see cref="RemoteCertificateValidation"/> only to trust
/// a private certificate authority or a test certificate.
/// </remarks>
public sealed class TurnTlsOptions
{
    /// <summary>
    /// Gets a callback that decides whether the server certificate is accepted, in place of the platform's
    /// validation; null for the platform's validation.
    /// </summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidation { get; init; }
}

/// <summary>
/// An ICE server URL parsed per RFC 7064 (<c>stun:host[:port]</c>, <c>stuns:host[:port]</c>) and RFC 7065
/// (<c>turn:host[:port][?transport=udp|tcp]</c>, <c>turns:host[:port][?transport=tcp]</c>). An IPv6 address is
/// written in brackets, such as <c>turn:[2001:db8::1]:3478</c>; the default port is 3478 for <c>stun:</c> and
/// <c>turn:</c> and 5349 for <c>stuns:</c> and <c>turns:</c>.
/// </summary>
public sealed class IceServerUri
{
    /// <summary>The default port of <c>stun:</c> and <c>turn:</c>.</summary>
    public const int DefaultPort = 3478;

    /// <summary>The default port of <c>stuns:</c> and <c>turns:</c>.</summary>
    public const int DefaultTlsPort = 5349;

    private IceServerUri(IceServerScheme scheme, string host, int port, IceServerTransport transport)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
        Transport = transport;
    }

    /// <summary>Gets the scheme.</summary>
    public IceServerScheme Scheme { get; }

    /// <summary>Gets the host: a name, an IPv4 address, or an IPv6 address without its brackets.</summary>
    public string Host { get; }

    /// <summary>Gets the port, the scheme's default when the URL names none.</summary>
    public int Port { get; }

    /// <summary>Gets the transport between the client and the server.</summary>
    public IceServerTransport Transport { get; }

    /// <summary>Gets a value indicating whether the server is a TURN server.</summary>
    public bool IsTurn => Scheme is IceServerScheme.Turn or IceServerScheme.Turns;

    /// <summary>Parses an ICE server URL.</summary>
    /// <exception cref="FormatException">The URL is not a valid ICE server URL; the message says why.</exception>
    public static IceServerUri Parse(string value)
    {
        return TryParse(value, out IceServerUri? uri, out string? error)
            ? uri
            : throw new FormatException($"'{value}' is not a valid ICE server URL: {error}");
    }

    /// <summary>Parses the original text of an ICE server URI.</summary>
    /// <exception cref="FormatException">The URL is not a valid ICE server URL; the message says why.</exception>
    public static IceServerUri Parse(Uri value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Parse(value.OriginalString);
    }

    /// <summary>Attempts to parse the original text of an ICE server URI.</summary>
    public static bool TryParse(
        Uri? value,
        [NotNullWhen(true)] out IceServerUri? uri,
        [NotNullWhen(false)] out string? error)
    {
        return TryParse(value?.OriginalString, out uri, out error);
    }

    /// <summary>
    /// Attempts to parse an ICE server URL. On failure <paramref name="error"/> says what is wrong, in a phrase that
    /// completes "The URL ...", such as "has no host".
    /// </summary>
    public static bool TryParse(
        string? value,
        [NotNullWhen(true)] out IceServerUri? uri,
        [NotNullWhen(false)] out string? error)
    {
        uri = null;
        if (string.IsNullOrEmpty(value))
        {
            error = "is empty.";
            return false;
        }

        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                error = "contains whitespace or a control character.";
                return false;
            }
        }

        int colon = value.IndexOf(':');
        if (colon <= 0 || !TryParseScheme(value.AsSpan(0, colon), out IceServerScheme scheme))
        {
            error = "must start with stun:, stuns:, turn:, or turns:.";
            return false;
        }

        string schemeText = FormatScheme(scheme);
        string rest = value[(colon + 1)..];
        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            error = $"has '//' after the scheme, which ICE server URLs do not use (RFC 7064, RFC 7065); write {schemeText}:host[:port].";
            return false;
        }

        string? query = null;
        int question = rest.IndexOf('?');
        if (question >= 0)
        {
            query = rest[(question + 1)..];
            rest = rest[..question];
        }

        if (rest.Contains('@'))
        {
            error = "has user information; give the TURN user name and credential as Username and Credential, not in the URL.";
            return false;
        }

        if (rest.IndexOfAny(['/', '#']) >= 0)
        {
            error = "has a path or fragment; an ICE server URL is only scheme:host[:port] (RFC 7064, RFC 7065).";
            return false;
        }

        if (!TryParseHostAndPort(rest, out string host, out int? port, out error))
        {
            return false;
        }

        IceServerTransport transport = scheme switch
        {
            IceServerScheme.Stuns or IceServerScheme.Turns => IceServerTransport.Tls,
            _ => IceServerTransport.Udp
        };
        if (query is not null && !TryParseQuery(scheme, query, ref transport, out error))
        {
            return false;
        }

        int defaultPort = scheme is IceServerScheme.Stuns or IceServerScheme.Turns ? DefaultTlsPort : DefaultPort;
        uri = new IceServerUri(scheme, host, port ?? defaultPort, transport);
        error = null;
        return true;
    }

    /// <summary>
    /// Returns the URL in canonical form, without credentials: <c>turn:host:port</c> for TURN over UDP,
    /// <c>turn:host:port?transport=tcp</c> for TURN over TCP, and <c>turns:host:port</c> for TURN over TLS.
    /// </summary>
    public override string ToString()
    {
        string host = Host.Contains(':') ? "[" + Host + "]" : Host;
        string text = FormatScheme(Scheme) + ":" + host + ":" + Port.ToString(CultureInfo.InvariantCulture);
        return Scheme == IceServerScheme.Turn && Transport == IceServerTransport.Tcp ? text + "?transport=tcp" : text;
    }

    /// <summary>Gets the server address when the host is an IP literal.</summary>
    internal bool TryGetAddress([NotNullWhen(true)] out IPAddress? address)
    {
        return IPAddress.TryParse(Host, out address);
    }

    private static bool TryParseScheme(ReadOnlySpan<char> value, out IceServerScheme scheme)
    {
        if (value.Equals("stun", StringComparison.OrdinalIgnoreCase))
        {
            scheme = IceServerScheme.Stun;
        }
        else if (value.Equals("stuns", StringComparison.OrdinalIgnoreCase))
        {
            scheme = IceServerScheme.Stuns;
        }
        else if (value.Equals("turn", StringComparison.OrdinalIgnoreCase))
        {
            scheme = IceServerScheme.Turn;
        }
        else if (value.Equals("turns", StringComparison.OrdinalIgnoreCase))
        {
            scheme = IceServerScheme.Turns;
        }
        else
        {
            scheme = default;
            return false;
        }

        return true;
    }

    private static string FormatScheme(IceServerScheme scheme) => scheme switch
    {
        IceServerScheme.Stun => "stun",
        IceServerScheme.Stuns => "stuns",
        IceServerScheme.Turn => "turn",
        _ => "turns"
    };

    private static bool TryParseHostAndPort(string text, out string host, out int? port, [NotNullWhen(false)] out string? error)
    {
        host = string.Empty;
        port = null;
        string? portText;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            if (close < 0)
            {
                error = "has an IPv6 address without its closing ']'.";
                return false;
            }

            host = text[1..close];
            if (!IPAddress.TryParse(host, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                error = $"has '[{host}]', which is not an IPv6 address.";
                return false;
            }

            string after = text[(close + 1)..];
            if (after.Length == 0)
            {
                portText = null;
            }
            else if (after[0] == ':')
            {
                portText = after[1..];
            }
            else
            {
                error = $"has '{after}' after the IPv6 address; only ':port' may follow it.";
                return false;
            }
        }
        else
        {
            int colon = text.IndexOf(':');
            if (colon >= 0 && text.IndexOf(':', colon + 1) >= 0)
            {
                error = "has an IPv6 address without brackets; write it in brackets, as in turn:[2001:db8::1]:3478.";
                return false;
            }

            host = colon < 0 ? text : text[..colon];
            portText = colon < 0 ? null : text[(colon + 1)..];
            if (host.Length == 0)
            {
                error = "has no host.";
                return false;
            }

            if (!IsValidHostName(host, out error))
            {
                return false;
            }
        }

        if (portText is not null)
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
                parsed is < 1 or > IPEndPoint.MaxPort)
            {
                error = portText.Length == 0
                    ? "has ':' after the host but no port."
                    : $"has the port '{portText}', which is not a number from 1 to 65535.";
                return false;
            }

            port = parsed;
        }

        error = null;
        return true;
    }

    private static bool IsValidHostName(string host, [NotNullWhen(false)] out string? error)
    {
        bool numeric = true;
        foreach (char ch in host)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '.' or '_'))
            {
                error = $"has the host '{host}', which contains '{ch}'; a host is a name, an IPv4 address, or an IPv6 address in brackets.";
                return false;
            }

            numeric &= char.IsAsciiDigit(ch) || ch == '.';
        }

        if (numeric && (!IPAddress.TryParse(host, out IPAddress? address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            host.Split('.').Length != 4))
        {
            error = $"has the host '{host}', which is not a valid IPv4 address.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseQuery(IceServerScheme scheme, string query, ref IceServerTransport transport, [NotNullWhen(false)] out string? error)
    {
        if (scheme is IceServerScheme.Stun or IceServerScheme.Stuns)
        {
            error = "has a query; stun: and stuns: URLs take none (RFC 7064).";
            return false;
        }

        const string Prefix = "transport=";
        if (!query.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = $"has the query '?{query}'; only ?transport=udp or ?transport=tcp may follow the host (RFC 7065).";
            return false;
        }

        string value = query[Prefix.Length..];
        if (value.Equals("udp", StringComparison.OrdinalIgnoreCase))
        {
            if (scheme == IceServerScheme.Turns)
            {
                error = "asks for turns: over UDP (DTLS), which is not supported; use turns:host?transport=tcp, or turn:host?transport=udp.";
                return false;
            }

            transport = IceServerTransport.Udp;
        }
        else if (value.Equals("tcp", StringComparison.OrdinalIgnoreCase))
        {
            transport = scheme == IceServerScheme.Turns ? IceServerTransport.Tls : IceServerTransport.Tcp;
        }
        else
        {
            error = $"has the transport '{value}'; it must be udp or tcp (RFC 7065).";
            return false;
        }

        error = null;
        return true;
    }
}
