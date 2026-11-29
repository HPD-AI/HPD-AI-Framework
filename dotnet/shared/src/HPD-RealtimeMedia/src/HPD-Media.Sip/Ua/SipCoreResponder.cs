#nullable enable

using System.Net;

namespace HPD.Media.Sip;

/// <summary>
/// The core responder: the checks every out-of-dialog request passes before a handler sees it, in
/// the order of RFC 3261 section 8.2 (method, Request-URI, Require, content), and the answers for requests no handler
/// claims, with an honest <c>Allow</c> and <c>Supported</c>.
/// </summary>
/// <remarks>
/// <list type="table">
/// <item><term>501</term><description>Extension method without a handler (RFC 3261 section 21.5.2; <c>re/sip/transp.c:387-397</c>).</description></item>
/// <item><term>405</term><description>Known method without a handler, with <c>Allow</c> listing only handled methods (RFC 3261 section 8.2.1).</description></item>
/// <item><term>481</term><description>BYE, UPDATE, or PRACK outside any dialog: methods the stack handles, but only in dialogs (RFC 3261 section 15.1.2; RFC 3311 section 5.2).</description></item>
/// <item><term>416</term><description>Request-URI scheme other than sip, sips, tel (RFC 3261 section 8.2.2.1).</description></item>
/// <item><term>404</term><description>Request-URI host not ours, only when <see cref="SipStackOptions.AcceptAnyRequestUri"/> is false (RFC 3261 section 8.2.2.1).</description></item>
/// <item><term>420</term><description><c>Require</c> with option tags we do not support, listed in <c>Unsupported</c> (RFC 3261 section 8.2.2.3).</description></item>
/// <item><term>415</term><description><c>Content-Encoding</c> other than identity (with <c>Accept-Encoding: identity</c>), or an INVITE body of a type we cannot use (with <c>Accept</c>) (RFC 3261 section 8.2.3).</description></item>
/// <item><term>406</term><description>An INVITE whose <c>Accept</c> excludes every session description type (RFC 4475 section 3.3.15).</description></item>
/// <item><term>400</term><description>An INVITE with more than one Replaces header (RFC 3891 section 3).</description></item>
/// <item><term>200</term><description>OPTIONS without a handler: <c>Allow</c>, <c>Accept</c>, <c>Supported</c>, <c>Accept-Encoding</c>, <c>Accept-Language</c>, no body (RFC 3261 section 11.2).</description></item>
/// <item><term>480</term><description>INVITE while no incoming INVITE handler is set.</description></item>
/// </list>
/// Max-Forwards 0 does not stop a request at the UA (RFC 4475 section 3.3.11); merged requests (482) and the
/// overload 503 belong to the transaction layer and the stack's queues.
/// </remarks>
internal sealed class SipCoreResponder
{

    private readonly SipStackOptions options;
    private readonly Func<IReadOnlyCollection<SipMethod>> mappedMethods;
    private readonly Func<IReadOnlyList<SipListener>> listeners;

    public SipCoreResponder(SipStackOptions options, Func<IReadOnlyCollection<SipMethod>> mappedMethods, Func<IReadOnlyList<SipListener>> listeners)
    {
        this.options = options;
        this.mappedMethods = mappedMethods;
        this.listeners = listeners;
        Accept = string.Join(", ", options.SessionContentTypes.Append(SipMultipartType).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The multipart type accepted for INVITE bodies in addition to the session description types (RFC 5621).</summary>
    public const string SipMultipartType = "multipart/mixed";

    /// <summary>Gets the warn-agent of Warning headers (RFC 3261 section 20.43): the user agent as a token.</summary>
    public string WarningAgent => string.Concat(options.UserAgent.Select(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '-'));

    /// <summary>Gets the <c>Accept</c> value: the session description types and <c>multipart/mixed</c>.</summary>
    public string Accept { get; }

    /// <summary>
    /// Gets or sets the methods the stack handles itself whatever handlers are mapped: INVITE, ACK, BYE, CANCEL, OPTIONS, and
    /// UPDATE, plus PRACK while reliable provisional responses are enabled.
    /// </summary>
    public IReadOnlyList<SipMethod> CoreMethods { get; set; } =
        [SipMethod.Invite, SipMethod.Ack, SipMethod.Bye, SipMethod.Cancel, SipMethod.Options, SipMethod.Update, SipMethod.Prack];

    /// <summary>Gets or sets the option tags the stack implements and has enabled, for <c>Supported</c> and the <c>Require</c> check.</summary>
    public IReadOnlyList<string> SupportedOptionTags { get; set; } = ["replaces", "norefersub"];

    /// <summary>Gets the <c>Allow</c> value: the core methods plus every method with a mapped handler, in a stable order.</summary>
    public string Allow
    {
        get
        {
            var methods = new List<SipMethod>(CoreMethods);
            foreach (SipMethod method in mappedMethods())
            {
                if (!methods.Contains(method))
                {
                    methods.Add(method);
                }
            }

            return string.Join(", ", methods.Select(static method => method.Name));
        }
    }

    /// <summary>Gets the <c>Supported</c> value, or null when no option tag is enabled.</summary>
    public string? Supported => SupportedOptionTags.Count == 0 ? null : string.Join(", ", SupportedOptionTags);

    /// <summary>
    /// Runs the checks of RFC 3261 section 8.2.1 and 8.2.2 on an out-of-dialog request: method, Request-URI scheme and host,
    /// <c>Require</c>. Returns 0 when the request passes, else the status to answer, with <paramref name="decorate"/> adding
    /// the headers that status needs.
    /// </summary>
    public int Inspect(SipRequest request, bool hasHandler, out Action<SipResponse>? decorate)
    {
        decorate = null;
        SipMethod method = request.Method;
        if (!hasHandler)
        {
            if (!method.IsKnown)
            {
                return 501;
            }

            if ((method == SipMethod.Bye || method == SipMethod.Update || method == SipMethod.Prack) && CoreMethods.Contains(method))
            {
                return 481;
            }

            if (method != SipMethod.Invite && method != SipMethod.Options)
            {
                string allow = Allow;
                decorate = response => response.Headers.Set(SipHeaderNames.Allow, allow);
                return 405;
            }
        }

        SipUri uri = request.RequestUri;
        if (uri.Scheme is not (SipUriScheme.Sip or SipUriScheme.Sips or SipUriScheme.Tel))
        {
            return 416;
        }

        if (!options.AcceptAnyRequestUri && uri.IsSip && !IsLocalHost(uri.Host))
        {
            return 404;
        }

        if (FindUnsupported(request) is { } unsupported)
        {
            decorate = response => response.Headers.Set(SipHeaderNames.Unsupported, unsupported);
            return 420;
        }

        return 0;
    }

    /// <summary>
    /// Runs the content checks of RFC 3261 section 8.2.3: a <c>Content-Encoding</c> other than identity is refused for
    /// every request; for INVITE also a body type outside <see cref="Accept"/>, an <c>Accept</c> that excludes every session
    /// description type (406), and more than one Replaces header (400).
    /// </summary>
    public int InspectContent(SipRequest request, out Action<SipResponse>? decorate)
    {
        decorate = null;
        bool hasBody = !request.Body.IsEmpty;
        if (hasBody && request.Headers.TryGet(SipHeaderFields.ContentEncoding, out IReadOnlyList<string>? encodings) &&
            encodings.Any(static encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            decorate = static response => response.Headers.Set(SipHeaderNames.AcceptEncoding, "identity");
            return 415;
        }

        if (request.Method != SipMethod.Invite)
        {
            return 0;
        }

        if (hasBody && (request.ContentType is not { } type || !IsAcceptedBodyType(type)))
        {
            string accept = Accept;
            decorate = response => response.Headers.Set(SipHeaderNames.Accept, accept);
            return 415;
        }

        if (request.Headers.Contains(SipHeaderNames.Accept) && !AcceptsSessionType(request))
        {
            // RFC 4475 section 3.3.15: 406 with a Warning naming the problem.
            string accept = Accept;
            string warning = new SipWarning(399, WarningAgent, "No acceptable session description type").ToString();
            decorate = response =>
            {
                response.Headers.Set(SipHeaderNames.Accept, accept);
                response.Headers.Add(SipHeaderNames.Warning, warning);
            };
            return 406;
        }

        if (request.Headers.CountOf(SipHeaderNames.Replaces) > 1)
        {
            return 400;
        }

        return 0;
    }

    /// <summary>Fills the core answer to OPTIONS (RFC 3261 section 11.2): capabilities only, no body.</summary>
    public void FillOptionsAnswer(SipResponse response)
    {
        response.Headers.Set(SipHeaderNames.Allow, Allow);
        response.Headers.Set(SipHeaderNames.Accept, Accept);
        if (Supported is { } supported)
        {
            response.Headers.Set(SipHeaderNames.Supported, supported);
        }

        response.Headers.Set(SipHeaderNames.AcceptEncoding, "identity");
        response.Headers.Set(SipHeaderNames.AcceptLanguage, "en");
    }

    /// <summary>Returns the comma-separated option tags of <c>Require</c> we do not support, or null (never for ACK and CANCEL).</summary>
    public string? FindUnsupported(SipRequest request)
    {
        if (request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel ||
            !request.Headers.TryGet(SipHeaderFields.Require, out IReadOnlyList<string>? required))
        {
            return null;
        }

        List<string>? unsupported = null;
        foreach (string tag in required)
        {
            if (!SupportedOptionTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                (unsupported ??= []).Add(tag);
            }
        }

        return unsupported is null ? null : string.Join(", ", unsupported);
    }

    private bool IsAcceptedBodyType(SipMediaType type)
    {
        string name = type.Type + "/" + type.Subtype;
        return name.Equals(SipMultipartType, StringComparison.OrdinalIgnoreCase) ||
               options.SessionContentTypes.Any(accepted => SameType(accepted, name));
    }

    private bool AcceptsSessionType(SipRequest request)
    {
        if (!request.Headers.TryGet(SipHeaderFields.Accept, out IReadOnlyList<SipMediaType>? accepted))
        {
            // An Accept the parser cannot read is not a reason to refuse the call.
            return true;
        }

        if (accepted.Count == 0)
        {
            // An empty Accept means no body is acceptable (RFC 3261 section 20.1); an INVITE answer then carries none,
            // which an offer-less exchange cannot avoid, so only an explicit list excluding our types is refused.
            return true;
        }

        foreach (SipMediaType media in accepted)
        {
            foreach (string ours in options.SessionContentTypes)
            {
                int slash = ours.IndexOf('/');
                string type = slash < 0 ? ours : ours[..slash];
                string subtype = slash < 0 ? "" : ours[(slash + 1)..];
                bool typeMatches = media.Type == "*" || media.Type.Equals(type, StringComparison.OrdinalIgnoreCase);
                bool subtypeMatches = media.Subtype == "*" || media.Subtype.Equals(subtype, StringComparison.OrdinalIgnoreCase);
                if (typeMatches && subtypeMatches)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool SameType(string configured, string actual)
    {
        int semicolon = configured.IndexOf(';');
        ReadOnlySpan<char> bare = semicolon < 0 ? configured : configured.AsSpan(0, semicolon);
        return bare.Trim().Equals(actual, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsLocalHost(string host)
    {
        foreach (string domain in options.LocalDomains)
        {
            if (string.Equals(domain, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        bool isAddress = IPAddress.TryParse(host.AsSpan().Trim("[]"), out IPAddress? address);
        foreach (SipListener listener in listeners())
        {
            if (listener.PublicHost is { } publicHost && string.Equals(publicHost, host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (isAddress)
            {
                IPAddress normalized = SipLocalAddresses.Normalize(address!);
                if (listener.IsWildcard ? IsLocalInterfaceAddress(normalized) : listener.BoundEndPoint.Address.Equals(normalized))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsLocalInterfaceAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            foreach (System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (System.Net.NetworkInformation.UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (SipLocalAddresses.Normalize(unicast.Address).Equals(address))
                    {
                        return true;
                    }
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
        }

        return false;
    }
}
