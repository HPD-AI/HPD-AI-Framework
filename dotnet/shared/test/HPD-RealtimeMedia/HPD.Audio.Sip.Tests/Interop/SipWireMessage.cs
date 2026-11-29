#nullable enable

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// One SIP message (RFC 3261 section 7) as the test-only <see cref="ScriptedSipPeer"/> reads and writes it: a start
/// line, ordered headers, and a body. Parsing is lenient where real peers are (compact header names, folded header
/// lines, bare LF line endings, leading keep-alive CRLFs, several values in one header, case-insensitive names) and
/// strict where a wrong guess would corrupt a dialog (a Content-Length longer than the datagram is malformed).
/// </summary>
/// <remarks>This is not the SIP stack of the library; it carries just enough of RFC 3261 to drive PBX interop tests.</remarks>
internal sealed class SipWireMessage
{
    // RFC 3261 section 7.3.3 and the IANA registry of compact forms.
    private static readonly Dictionary<string, string> CompactForms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = "Accept-Contact",
        ["b"] = "Referred-By",
        ["c"] = "Content-Type",
        ["d"] = "Request-Disposition",
        ["e"] = "Content-Encoding",
        ["f"] = "From",
        ["i"] = "Call-ID",
        ["j"] = "Reject-Contact",
        ["k"] = "Supported",
        ["l"] = "Content-Length",
        ["m"] = "Contact",
        ["n"] = "Identity-Info",
        ["o"] = "Event",
        ["r"] = "Refer-To",
        ["s"] = "Subject",
        ["t"] = "To",
        ["u"] = "Allow-Events",
        ["v"] = "Via",
        ["x"] = "Session-Expires",
        ["y"] = "Identity"
    };

    // Headers whose values are comma-separated lists that may be split across or joined within header lines
    // (RFC 3261 section 7.3.1). Contact is a list too, except for the "*" form.
    private static readonly HashSet<string> ListHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Via", "Route", "Record-Route", "Contact", "Allow", "Supported", "Require", "Proxy-Require", "Unsupported"
    };

    private readonly List<KeyValuePair<string, string>> headers = [];

    private SipWireMessage()
    {
    }

    /// <summary>Gets the method of a request, or null for a response.</summary>
    public string? Method { get; private set; }

    /// <summary>Gets the Request-URI of a request, or null for a response.</summary>
    public string? RequestUri { get; private set; }

    /// <summary>Gets the status code of a response, or 0 for a request.</summary>
    public int StatusCode { get; private set; }

    /// <summary>Gets the reason phrase of a response (possibly empty), or null for a request.</summary>
    public string? ReasonPhrase { get; private set; }

    /// <summary>Gets the body, empty when there is none.</summary>
    public string Body { get; private set; } = string.Empty;

    /// <summary>Gets a value indicating whether this is a request.</summary>
    public bool IsRequest => Method is not null;

    /// <summary>Gets the headers in order, with full (not compact) names; list headers are split into one entry per value.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => headers;

    /// <summary>Gets the Call-ID.</summary>
    public string CallId => Get("Call-ID") ?? string.Empty;

    /// <summary>Gets the CSeq number.</summary>
    public uint CSeqNumber => ParseCSeq(Get("CSeq")).Number;

    /// <summary>Gets the CSeq method.</summary>
    public string CSeqMethod => ParseCSeq(Get("CSeq")).Method;

    /// <summary>Gets the top Via, parsed, or null when there is none.</summary>
    public SipVia? TopVia => Get("Via") is { } via && SipVia.TryParse(via, out SipVia? parsed) ? parsed : null;

    /// <summary>Gets the tag parameter of the From header, or null.</summary>
    public string? FromTag => Get("From") is { } from ? SipNameAddress.Parse(from).Tag : null;

    /// <summary>Gets the tag parameter of the To header, or null.</summary>
    public string? ToTag => Get("To") is { } to ? SipNameAddress.Parse(to).Tag : null;

    /// <summary>Gets a value indicating whether the body is SDP.</summary>
    public bool HasSdp =>
        Body.Length > 0 &&
        (Get("Content-Type") is not { } type || type.Split(';')[0].Trim().Equals("application/sdp", StringComparison.OrdinalIgnoreCase));

    /// <summary>Creates a request.</summary>
    public static SipWireMessage Request(string method, string requestUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);
        return new SipWireMessage { Method = method, RequestUri = requestUri };
    }

    /// <summary>Creates a response.</summary>
    public static SipWireMessage Response(int statusCode, string reasonPhrase)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        return new SipWireMessage { StatusCode = statusCode, ReasonPhrase = reasonPhrase };
    }

    /// <summary>Parses a datagram; returns false for keep-alives, non-SIP data, and malformed messages.</summary>
    public static bool TryParse(ReadOnlySpan<byte> datagram, out SipWireMessage? message, out string? error)
    {
        message = null;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(datagram);
        }
        catch (DecoderFallbackException)
        {
            error = "The message is not UTF-8.";
            return false;
        }

        return TryParse(text, out message, out error);
    }

    /// <summary>Parses message text; returns false for keep-alives, non-SIP text, and malformed messages.</summary>
    public static bool TryParse(string text, out SipWireMessage? message, out string? error)
    {
        message = null;
        error = null;

        // Keep-alives (RFC 5626 section 3.5.1: CRLFCRLF) and stray empty lines before the start line (RFC 3261 7.5).
        int start = 0;
        while (start < text.Length && (text[start] == '\r' || text[start] == '\n'))
        {
            start++;
        }

        if (start == text.Length)
        {
            error = "Keep-alive.";
            return false;
        }

        // Find the end of the header section: an empty line (CRLFCRLF, or LFLF from lenient peers).
        int headerEnd = -1;
        int bodyStart = -1;
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] != '\n')
            {
                continue;
            }

            int next = i + 1;
            if (next < text.Length && text[next] == '\r')
            {
                next++;
            }

            if (next < text.Length && text[next] == '\n')
            {
                headerEnd = i;
                bodyStart = next + 1;
                break;
            }

            if (next >= text.Length)
            {
                headerEnd = i;
                bodyStart = text.Length;
                break;
            }
        }

        if (headerEnd < 0)
        {
            error = "No empty line ends the headers.";
            return false;
        }

        string[] rawLines = text[start..headerEnd].Split('\n');
        var lines = new List<string>(rawLines.Length);
        foreach (string raw in rawLines)
        {
            string line = raw.TrimEnd('\r');
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && lines.Count > 1)
            {
                // Header folding (RFC 3261 section 7.3.1): a line starting with whitespace continues the previous one.
                lines[^1] = lines[^1] + " " + line.Trim();
            }
            else if (line.Length > 0)
            {
                lines.Add(line);
            }
        }

        if (lines.Count == 0)
        {
            error = "No start line.";
            return false;
        }

        var parsed = new SipWireMessage();
        if (!parsed.TryParseStartLine(lines[0], out error))
        {
            return false;
        }

        for (int i = 1; i < lines.Count; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                error = $"Header line without a name: '{lines[i]}'.";
                return false;
            }

            string name = lines[i][..colon].Trim();
            if (name.Length == 0 || name.AsSpan().ContainsAny(" \t"))
            {
                error = $"Invalid header name '{name}'.";
                return false;
            }

            parsed.Add(name, lines[i][(colon + 1)..].Trim());
        }

        if (parsed.Get("Call-ID") is null || parsed.Get("CSeq") is null || parsed.Get("Via") is null ||
            parsed.Get("From") is null || parsed.Get("To") is null)
        {
            error = "A mandatory header (Call-ID, CSeq, Via, From, To) is missing.";
            return false;
        }

        (uint _, string cseqMethod) = ParseCSeq(parsed.Get("CSeq"));
        if (cseqMethod.Length == 0)
        {
            error = $"Invalid CSeq '{parsed.Get("CSeq")}'.";
            return false;
        }

        string body = text[bodyStart..];
        if (parsed.Get("Content-Length") is { } lengthText)
        {
            if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length < 0)
            {
                error = $"Invalid Content-Length '{lengthText}'.";
                return false;
            }

            int available = Encoding.UTF8.GetByteCount(body);
            if (length > available)
            {
                // RFC 3261 section 18.3: a datagram shorter than Content-Length is discarded.
                error = $"Content-Length {length} exceeds the {available} body bytes received.";
                return false;
            }

            // Content-Length counts bytes; extra bytes after it are ignored (RFC 3261 section 18.3).
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            body = Encoding.UTF8.GetString(bytes, 0, length);
        }

        parsed.Body = body;
        message = parsed;
        return true;
    }

    /// <summary>Gets the first value of a header, by full or compact name, or null.</summary>
    public string? Get(string name)
    {
        string full = FullName(name);
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (header.Key.Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }

    /// <summary>Gets every value of a header in order, list headers split into their elements.</summary>
    public IReadOnlyList<string> GetAll(string name)
    {
        string full = FullName(name);
        var values = new List<string>();
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (header.Key.Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                values.Add(header.Value);
            }
        }

        return values;
    }

    /// <summary>Appends a header; a list header value with several comma-separated elements becomes several entries.</summary>
    public SipWireMessage Add(string name, string value)
    {
        string full = FullName(name);
        if (ListHeaders.Contains(full) && value != "*")
        {
            foreach (string element in SplitList(value))
            {
                headers.Add(new KeyValuePair<string, string>(full, element));
            }
        }
        else
        {
            headers.Add(new KeyValuePair<string, string>(full, value));
        }

        return this;
    }

    /// <summary>Replaces every value of a header with one value.</summary>
    public SipWireMessage Set(string name, string value)
    {
        Remove(name);
        return Add(name, value);
    }

    /// <summary>Removes every value of a header.</summary>
    public SipWireMessage Remove(string name)
    {
        string full = FullName(name);
        headers.RemoveAll(header => header.Key.Equals(full, StringComparison.OrdinalIgnoreCase));
        return this;
    }

    /// <summary>Sets an SDP body with its Content-Type, or clears the body.</summary>
    public SipWireMessage WithSdp(string? sdp)
    {
        Remove("Content-Type");
        if (string.IsNullOrEmpty(sdp))
        {
            Body = string.Empty;
            return this;
        }

        Body = sdp;
        return Add("Content-Type", "application/sdp");
    }

    /// <summary>Writes the message with CRLF line endings and a Content-Length that counts body bytes.</summary>
    public byte[] ToBytes() => Encoding.UTF8.GetBytes(ToString());

    /// <inheritdoc />
    public override string ToString()
    {
        var builder = new StringBuilder(512 + Body.Length);
        if (IsRequest)
        {
            builder.Append(Method).Append(' ').Append(RequestUri).Append(" SIP/2.0\r\n");
        }
        else
        {
            builder.Append("SIP/2.0 ").Append(StatusCode.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ReasonPhrase).Append("\r\n");
        }

        foreach (KeyValuePair<string, string> header in headers)
        {
            if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        builder.Append("Content-Length: ").Append(Encoding.UTF8.GetByteCount(Body).ToString(CultureInfo.InvariantCulture)).Append("\r\n\r\n");
        builder.Append(Body);
        return builder.ToString();
    }

    /// <summary>A short description for logs: the start line and the CSeq.</summary>
    public string Describe() => IsRequest
        ? $"{Method} {RequestUri} (CSeq {Get("CSeq")})"
        : $"{StatusCode} {ReasonPhrase} (CSeq {Get("CSeq")})";

    /// <summary>Splits a header value at commas outside quoted strings and angle brackets.</summary>
    public static List<string> SplitList(string value)
    {
        var parts = new List<string>();
        bool quoted = false;
        int angle = 0;
        int begin = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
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
            else if (c == '<')
            {
                angle++;
            }
            else if (c == '>' && angle > 0)
            {
                angle--;
            }
            else if (c == ',' && angle == 0)
            {
                AddPart(value[begin..i]);
                begin = i + 1;
            }
        }

        AddPart(value[begin..]);
        return parts;

        void AddPart(string part)
        {
            string trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                parts.Add(trimmed);
            }
        }
    }

    /// <summary>A random token for tags, branches, and Call-IDs (RFC 3261 section 19.3: at least 32 bits of randomness).</summary>
    public static string NewToken(int bytes = 8) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>A new Via branch with the RFC 3261 magic cookie (section 8.1.1.7).</summary>
    public static string NewBranch() => SipVia.MagicCookie + NewToken(10);

    /// <summary>Formats a host for a URI or Via: IPv6 in brackets.</summary>
    public static string FormatHost(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();

    private static string FullName(string name) => CompactForms.TryGetValue(name, out string? full) ? full : CanonicalName(name);

    private static string CanonicalName(string name) => name.ToLowerInvariant() switch
    {
        "call-id" => "Call-ID",
        "cseq" => "CSeq",
        "www-authenticate" => "WWW-Authenticate",
        "max-forwards" => "Max-Forwards",
        "content-length" => "Content-Length",
        "content-type" => "Content-Type",
        "record-route" => "Record-Route",
        "user-agent" => "User-Agent",
        _ => name
    };

    private static (uint Number, string Method) ParseCSeq(string? value)
    {
        if (value is null)
        {
            return (0, string.Empty);
        }

        string[] parts = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
        {
            return (0, string.Empty);
        }

        return (number, parts[1]);
    }

    private bool TryParseStartLine(string line, out string? error)
    {
        error = null;
        if (line.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase))
        {
            // Status-Line = SIP-Version SP Status-Code SP Reason-Phrase; the phrase may be empty or hold spaces.
            string[] parts = line.Split(' ', 3);
            if (parts.Length < 2 || !parts[0].Equals("SIP/2.0", StringComparison.OrdinalIgnoreCase) ||
                parts[1].Length != 3 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int code) ||
                code is < 100 or > 699)
            {
                error = $"Invalid status line '{line}'.";
                return false;
            }

            StatusCode = code;
            ReasonPhrase = parts.Length == 3 ? parts[2].Trim() : string.Empty;
            return true;
        }

        string[] request = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (request.Length != 3 || !request[2].Equals("SIP/2.0", StringComparison.OrdinalIgnoreCase) || !request[1].Contains(':'))
        {
            error = $"Invalid start line '{line}'.";
            return false;
        }

        Method = request[0].ToUpperInvariant();
        RequestUri = request[1];
        return true;
    }
}

/// <summary>A parsed Via header value (RFC 3261 section 20.42, RFC 3581).</summary>
internal sealed class SipVia
{
    /// <summary>The branch prefix of RFC 3261 compliant transactions (section 8.1.1.7).</summary>
    public const string MagicCookie = "z9hG4bK";

    private SipVia(string transport, string host, int? port, IReadOnlyList<KeyValuePair<string, string?>> parameters)
    {
        Transport = transport;
        Host = host;
        Port = port;
        Parameters = parameters;
    }

    /// <summary>Gets the transport, such as UDP.</summary>
    public string Transport { get; }

    /// <summary>Gets the sent-by host (without IPv6 brackets).</summary>
    public string Host { get; }

    /// <summary>Gets the sent-by port, or null when absent.</summary>
    public int? Port { get; }

    /// <summary>Gets the parameters in order; a flag parameter has a null value.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Parameters { get; }

    /// <summary>Gets the branch parameter, or null.</summary>
    public string? Branch => Parameter("branch");

    /// <summary>Gets the received parameter, or null.</summary>
    public string? Received => Parameter("received");

    /// <summary>Gets a value indicating whether the rport parameter is present, with or without a value.</summary>
    public bool HasRport => Parameters.Any(p => p.Key.Equals("rport", StringComparison.OrdinalIgnoreCase));

    /// <summary>Gets the rport value, or null when absent or empty.</summary>
    public int? Rport => int.TryParse(Parameter("rport"), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : null;

    /// <summary>Parses one Via value such as <c>SIP/2.0/UDP 10.0.0.1:5060;branch=z9hG4bK1;rport</c>.</summary>
    public static bool TryParse(string value, out SipVia? via)
    {
        via = null;

        // sent-protocol may carry whitespace around the slashes (RFC 3261 section 25.1, "SLASH").
        int index = 0;
        string[] protocol = new string[3];
        for (int part = 0; part < 3; part++)
        {
            while (index < value.Length && char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            int begin = index;
            while (index < value.Length && value[index] != '/' && !char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            protocol[part] = value[begin..index];
            while (index < value.Length && char.IsWhiteSpace(value[index]))
            {
                index++;
            }

            if (part < 2)
            {
                if (index >= value.Length || value[index] != '/')
                {
                    return false;
                }

                index++;
            }
        }

        if (!protocol[0].Equals("SIP", StringComparison.OrdinalIgnoreCase) || protocol[1] != "2.0" || protocol[2].Length == 0)
        {
            return false;
        }

        string rest = value[index..].Trim();
        int semicolon = rest.IndexOf(';');
        string sentBy = (semicolon < 0 ? rest : rest[..semicolon]).Trim();
        if (!TryParseHostPort(sentBy, out string host, out int? port))
        {
            return false;
        }

        var parameters = new List<KeyValuePair<string, string?>>();
        if (semicolon >= 0)
        {
            foreach (string raw in rest[(semicolon + 1)..].Split(';'))
            {
                string parameter = raw.Trim();
                if (parameter.Length == 0)
                {
                    continue;
                }

                int equals = parameter.IndexOf('=');
                parameters.Add(equals < 0
                    ? new KeyValuePair<string, string?>(parameter, null)
                    : new KeyValuePair<string, string?>(parameter[..equals].Trim(), parameter[(equals + 1)..].Trim().Trim('"')));
            }
        }

        via = new SipVia(protocol[2].ToUpperInvariant(), host, port, parameters);
        return true;
    }

    /// <summary>Parses <c>host[:port]</c> with IPv6 references in brackets.</summary>
    public static bool TryParseHostPort(string text, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        string portText;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            host = text[1..close];
            portText = text[(close + 1)..];
        }
        else
        {
            int colon = text.LastIndexOf(':');
            host = colon < 0 ? text : text[..colon];
            portText = colon < 0 ? string.Empty : text[colon..];
        }

        if (host.Length == 0)
        {
            return false;
        }

        if (portText.Length > 0)
        {
            if (portText[0] != ':' ||
                !int.TryParse(portText.AsSpan(1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                value is < 1 or > 65535)
            {
                return false;
            }

            port = value;
        }

        return true;
    }

    /// <summary>Gets a parameter value by name, or null; a flag parameter returns an empty string.</summary>
    public string? Parameter(string name)
    {
        foreach (KeyValuePair<string, string?> parameter in Parameters)
        {
            if (parameter.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return parameter.Value ?? string.Empty;
            }
        }

        return null;
    }
}

/// <summary>
/// A parsed name-addr or addr-spec header value (From, To, Contact, Route, Record-Route): the URI and the header
/// parameters after it. In the addr-spec form, parameters after the URI belong to the header (RFC 3261 section 20.10).
/// </summary>
internal sealed class SipNameAddress
{
    private SipNameAddress(string? displayName, string uri, IReadOnlyList<KeyValuePair<string, string?>> parameters)
    {
        DisplayName = displayName;
        Uri = uri;
        Parameters = parameters;
    }

    /// <summary>Gets the display name, unquoted, or null.</summary>
    public string? DisplayName { get; }

    /// <summary>Gets the URI, without angle brackets.</summary>
    public string Uri { get; }

    /// <summary>Gets the header parameters.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Parameters { get; }

    /// <summary>Gets the tag parameter, or null.</summary>
    public string? Tag => Parameter("tag");

    /// <summary>Gets a value indicating whether the URI carries the loose-routing <c>lr</c> parameter (RFC 3261 section 19.1.1).</summary>
    public bool IsLooseRoute => Uri.Split(';').Skip(1).Any(p => p.Trim().Split('=')[0].Equals("lr", StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses a header value.</summary>
    public static SipNameAddress Parse(string value)
    {
        string text = value.Trim();
        string? display = null;
        string uri;
        string parameterText;
        int open = IndexOfUnquoted(text, '<');
        if (open >= 0)
        {
            string before = text[..open].Trim();
            if (before.Length > 0)
            {
                display = before.StartsWith('"') && before.EndsWith('"') && before.Length >= 2
                    ? before[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal)
                    : before;
            }

            int close = text.IndexOf('>', open + 1);
            if (close < 0)
            {
                uri = text[(open + 1)..];
                parameterText = string.Empty;
            }
            else
            {
                uri = text[(open + 1)..close];
                parameterText = text[(close + 1)..];
            }
        }
        else
        {
            int semicolon = text.IndexOf(';');
            uri = semicolon < 0 ? text : text[..semicolon];
            parameterText = semicolon < 0 ? string.Empty : text[semicolon..];
        }

        var parameters = new List<KeyValuePair<string, string?>>();
        foreach (string raw in parameterText.Split(';'))
        {
            string parameter = raw.Trim();
            if (parameter.Length == 0)
            {
                continue;
            }

            int equals = parameter.IndexOf('=');
            parameters.Add(equals < 0
                ? new KeyValuePair<string, string?>(parameter, null)
                : new KeyValuePair<string, string?>(parameter[..equals].Trim(), parameter[(equals + 1)..].Trim().Trim('"')));
        }

        return new SipNameAddress(display, uri.Trim(), parameters);
    }

    /// <summary>Gets a header parameter by name, or null; a flag parameter returns an empty string.</summary>
    public string? Parameter(string name)
    {
        foreach (KeyValuePair<string, string?> parameter in Parameters)
        {
            if (parameter.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return parameter.Value ?? string.Empty;
            }
        }

        return null;
    }

    private static int IndexOfUnquoted(string text, char target)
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
