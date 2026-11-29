#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// One Via value (RFC 3261 section 20.42): sent-protocol, sent-by, and parameters (<c>branch</c>, <c>received</c>,
/// <c>rport</c> of RFC 3581, <c>maddr</c>, <c>ttl</c>, <c>alias</c> of RFC 5923).
/// </summary>
public sealed class SipVia
{
    /// <summary>The RFC 3261 branch prefix (section 8.1.1.7).</summary>
    public const string MagicCookie = "z9hG4bK";

    /// <summary>Creates a Via value for SIP/2.0.</summary>
    /// <param name="transport">The transport token, such as <c>UDP</c>, <c>TCP</c>, or <c>TLS</c>.</param>
    /// <param name="host">The sent-by host: a name, IPv4 address, or IPv6 address (with or without brackets).</param>
    /// <param name="port">The sent-by port, or null.</param>
    /// <param name="parameters">The parameters, such as <c>branch</c> and <c>rport</c>, or null.</param>
    /// <exception cref="ArgumentException">The transport is not a token or the host is invalid.</exception>
    public SipVia(string transport, string host, int? port = null, SipParameters? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(host);
        if (!SipTextScanner.IsToken(transport))
        {
            throw new ArgumentException($"'{transport}' is not a transport token.", nameof(transport));
        }

        ReadOnlySpan<char> hostSpan = host;
        if (hostSpan.Length > 2 && hostSpan[0] == '[' && hostSpan[^1] == ']')
        {
            hostSpan = hostSpan[1..^1];
        }

        SipHostKind kind = SipHost.Classify(hostSpan);
        if (kind == SipHostKind.None)
        {
            throw new ArgumentException($"'{host}' is not a valid host.", nameof(host));
        }

        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "The port must be between 0 and 65535.");
        }

        ProtocolName = "SIP";
        ProtocolVersion = "2.0";
        Transport = transport;
        Host = hostSpan.Length == host.Length ? host : hostSpan.ToString();
        HostKind = kind;
        Port = port;
        Parameters = parameters ?? SipParameters.Empty;
    }

    private SipVia(string protocolName, string protocolVersion, string transport, string host, SipHostKind kind, int? port, SipParameters parameters)
    {
        ProtocolName = protocolName;
        ProtocolVersion = protocolVersion;
        Transport = transport;
        Host = host;
        HostKind = kind;
        Port = port;
        Parameters = parameters;
    }

    /// <summary>Gets the protocol name (normally <c>SIP</c>).</summary>
    public string ProtocolName { get; }

    /// <summary>Gets the protocol version (normally <c>2.0</c>).</summary>
    public string ProtocolVersion { get; }

    /// <summary>Gets the transport token as written (unknown transports are kept, RFC 4475 section 3.1.1.10).</summary>
    public string Transport { get; }

    /// <summary>Gets the transport as a <see cref="SipTransportProtocol"/>, or null for other transports (SCTP, WS, ...).</summary>
    public SipTransportProtocol? Protocol =>
        Transport.Equals("UDP", StringComparison.OrdinalIgnoreCase) ? SipTransportProtocol.Udp :
        Transport.Equals("TCP", StringComparison.OrdinalIgnoreCase) ? SipTransportProtocol.Tcp :
        Transport.Equals("TLS", StringComparison.OrdinalIgnoreCase) ? SipTransportProtocol.Tls : null;

    /// <summary>Gets the sent-by host (IPv6 without brackets).</summary>
    public string Host { get; }

    /// <summary>Gets what <see cref="Host"/> is.</summary>
    public SipHostKind HostKind { get; }

    /// <summary>Gets the sent-by port, or null.</summary>
    public int? Port { get; }

    /// <summary>Gets the parameters, values as written.</summary>
    public SipParameters Parameters { get; }

    /// <summary>Gets the <c>branch</c> parameter, or null.</summary>
    public string? Branch => Parameters["branch"];

    /// <summary>Gets whether the branch starts with the magic cookie (ASCII case-insensitive) and has more after it (RFC 3261 section 17.2.3).</summary>
    public bool HasRfc3261Branch => Branch is { Length: > 7 } branch && branch.StartsWith(MagicCookie, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the <c>received</c> parameter without brackets, or null (RFC 5118 section 4.5 accepts both forms).</summary>
    public string? Received
    {
        get
        {
            string? value = Parameters["received"];
            return value is { Length: > 2 } && value[0] == '[' && value[^1] == ']' ? value[1..^1] : value;
        }
    }

    /// <summary>Gets whether the <c>rport</c> parameter is present, as a flag or with a value (RFC 3581).</summary>
    public bool HasRport => Parameters.Contains("rport");

    /// <summary>Gets the value of <c>rport</c>, or null when absent or a flag.</summary>
    public int? Rport => Parameters["rport"] is { } value && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : null;

    /// <summary>Gets the <c>maddr</c> parameter, or null.</summary>
    public string? Maddr => Parameters["maddr"];

    /// <summary>Gets the <c>ttl</c> parameter, or null.</summary>
    public int? Ttl => Parameters["ttl"] is { } value && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int ttl) ? ttl : null;

    /// <summary>Gets whether the <c>alias</c> parameter is present (RFC 5923 connection reuse).</summary>
    public bool Alias => Parameters.Contains("alias");

    /// <summary>Parses one Via value.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipVia? via) =>
        TryParse(text, SipParameterSyntax.DefaultMaxParameters, out via);

    /// <summary>Parses one Via value or throws <see cref="FormatException"/>.</summary>
    public static SipVia Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out SipVia? via) ? via : throw new FormatException($"'{text}' is not a valid Via value.");
    }

    /// <summary>Returns a copy with a parameter set (null makes it a flag).</summary>
    public SipVia WithParameter(string name, string? value) =>
        new(ProtocolName, ProtocolVersion, Transport, Host, HostKind, Port, Parameters.With(name, value));

    /// <summary>Returns a copy without a parameter.</summary>
    public SipVia WithoutParameter(string name) =>
        new(ProtocolName, ProtocolVersion, Transport, Host, HostKind, Port, Parameters.Without(name));

    /// <summary>Returns the value: <c>SIP/2.0/UDP host:port;params</c>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder(64);
        builder.Append(ProtocolName).Append('/').Append(ProtocolVersion).Append('/').Append(Transport).Append(' ');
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
            builder.Append(':').Append(port.ToString(CultureInfo.InvariantCulture));
        }

        Parameters.AppendHeaderForm(builder);
        return builder.ToString();
    }

    internal static bool TryParse(ReadOnlySpan<char> text, int maxParameters, [NotNullWhen(true)] out SipVia? via)
    {
        via = null;
        var parameters = new List<SipParameter>();
        if (!SipViaSyntax.TryScan(text, maxParameters, parameters, out SipViaRanges ranges, out _))
        {
            return false;
        }

        via = new SipVia(
            ranges.ProtocolName.Slice(text).ToString(),
            ranges.ProtocolVersion.Slice(text).ToString(),
            ranges.Transport.Slice(text).ToString(),
            ranges.Host.Slice(text).ToString(),
            ranges.HostKind,
            ranges.Port >= 0 ? ranges.Port : null,
            SipParameters.FromList(parameters));
        return true;
    }
}

/// <summary>The offsets of a Via value's parts.</summary>
internal struct SipViaRanges
{
    public SipTextRange ProtocolName;
    public SipTextRange ProtocolVersion;
    public SipTextRange Transport;
    public SipTextRange Host;
    public SipHostKind HostKind;
    public int Port;
    public SipTextRange Branch;
}

/// <summary>The via-parm grammar of RFC 3261 section 25.1, scanned strictly and without allocating.</summary>
internal static class SipViaSyntax
{
    /// <summary>
    /// Scans one via-parm. LWS around the slashes, the colon, semicolons, and equals signs is allowed (RFC 4475 section
    /// 3.1.1.1); empty parameters are not (RFC 4475 section 3.1.2.1). Known parameters are validated: <c>ttl</c> 0-255,
    /// <c>rport</c> a flag or port, <c>received</c> an IP address with or without brackets, <c>maddr</c> a host.
    /// </summary>
    public static bool TryScan(ReadOnlySpan<char> text, int maxParameters, List<SipParameter>? parameters, out SipViaRanges ranges, out bool tooManyParameters)
    {
        ranges = default;
        ranges.Port = -1;
        ranges.Branch = SipTextRange.None;
        tooManyParameters = false;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        if (!scanner.TryReadToken(out ranges.ProtocolName) ||
            !scanner.TryConsumeSeparator('/') ||
            !scanner.TryReadToken(out ranges.ProtocolVersion) ||
            !scanner.TryConsumeSeparator('/') ||
            !scanner.TryReadToken(out ranges.Transport) ||
            !scanner.SkipLws())
        {
            return false;
        }

        if (scanner.Current == '[')
        {
            int close = scanner.Remaining.IndexOf(']');
            if (close < 0 || !SipHost.IsValidIPv6(scanner.Remaining[1..close]))
            {
                return false;
            }

            ranges.Host = new SipTextRange(scanner.Position + 1, close - 1);
            ranges.HostKind = SipHostKind.IPv6;
            scanner.Position += close + 1;
        }
        else
        {
            int start = scanner.Position;
            while (!scanner.AtEnd && SipTextScanner.IsHostChar(scanner.Current))
            {
                scanner.Position++;
            }

            ranges.Host = new SipTextRange(start, scanner.Position - start);
            ranges.HostKind = SipHost.Classify(ranges.Host.Slice(text));
            if (ranges.HostKind is SipHostKind.None or SipHostKind.IPv6)
            {
                return false;
            }
        }

        if (scanner.TryConsumeSeparator(':'))
        {
            int start = scanner.Position;
            while (!scanner.AtEnd && SipTextScanner.IsDigit(scanner.Current))
            {
                scanner.Position++;
            }

            if (!SipTextScanner.TryParseDecimal(text[start..scanner.Position], 65535, out ulong port))
            {
                return false;
            }

            ranges.Port = (int)port;
        }

        int count = 0;
        while (true)
        {
            scanner.SkipLws();
            if (scanner.AtEnd)
            {
                return true;
            }

            if (!scanner.TryConsume(';'))
            {
                return false;
            }

            scanner.SkipLws();
            if (!scanner.TryReadToken(out SipTextRange name))
            {
                return false;
            }

            if (++count > maxParameters)
            {
                tooManyParameters = true;
                return false;
            }

            SipTextRange value = SipTextRange.None;
            if (scanner.TryConsumeSeparator('=') && !SipParameterSyntax.TryScanValue(ref scanner, strict: true, out value))
            {
                return false;
            }

            ReadOnlySpan<char> nameText = name.Slice(text);
            ReadOnlySpan<char> valueText = value.Slice(text);
            if (!ValidateKnown(nameText, value.IsPresent, valueText))
            {
                return false;
            }

            if (!ranges.Branch.IsPresent && value.IsPresent && SipTextScanner.EqualsIgnoreCase(nameText, "branch"))
            {
                ranges.Branch = value;
            }

            parameters?.Add(new SipParameter(nameText.ToString(), value.IsPresent ? valueText.ToString() : null));
        }
    }

    private static bool ValidateKnown(ReadOnlySpan<char> name, bool hasValue, ReadOnlySpan<char> value)
    {
        if (SipTextScanner.EqualsIgnoreCase(name, "branch"))
        {
            return hasValue && SipTextScanner.IsToken(value);
        }

        if (SipTextScanner.EqualsIgnoreCase(name, "ttl"))
        {
            return hasValue && value.Length <= 3 && SipTextScanner.TryParseDecimal(value, 255, out _);
        }

        if (SipTextScanner.EqualsIgnoreCase(name, "rport"))
        {
            return !hasValue || SipTextScanner.TryParseDecimal(value, 65535, out _);
        }

        if (SipTextScanner.EqualsIgnoreCase(name, "received"))
        {
            if (!hasValue)
            {
                return false;
            }

            if (value.Length > 2 && value[0] == '[' && value[^1] == ']')
            {
                value = value[1..^1];
            }

            return SipHost.Classify(value) is SipHostKind.IPv4 or SipHostKind.IPv6;
        }

        if (SipTextScanner.EqualsIgnoreCase(name, "maddr"))
        {
            if (!hasValue)
            {
                return false;
            }

            if (value.Length > 2 && value[0] == '[' && value[^1] == ']')
            {
                value = value[1..^1];
            }

            return SipHost.Classify(value) != SipHostKind.None;
        }

        // Generic parameters: any token value, a host, or a quoted string; ':' only for addresses.
        return !hasValue || value[0] == '"' || value[0] == '[' || value.IndexOf(':') < 0 || SipHost.Classify(value) == SipHostKind.IPv6;
    }
}
