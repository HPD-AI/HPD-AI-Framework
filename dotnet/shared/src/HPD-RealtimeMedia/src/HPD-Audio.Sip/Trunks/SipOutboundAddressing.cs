#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// The addressing of an outbound INVITE through a trunk (design section 4.2): Request-URI, From, To, the optional
/// <c>P-Asserted-Identity</c> and <c>Privacy: id</c>, and the extra headers, built by <see cref="Create"/>.
/// </summary>
/// <remarks>
/// <para>
/// A number target goes to <c>sip:&lt;number&gt;@&lt;Address&gt;[;transport=...][;user=phone]</c> (Twilio requires
/// <c>sip:+E164@{trunk}.pstn.twilio.com</c>, else it drops the request), written in the trunk's
/// <see cref="SipOutboundTrunk.NumberFormat"/>. A <c>sip:</c> or <c>sips:</c> target (a PBX extension, a SIP address) is the
/// Request-URI as given. The To is the Request-URI without its routing parameters (<c>user=phone</c> stays, since it says what
/// the user part is). The From is <c>&lt;sip:&lt;caller&gt;@&lt;FromHost&gt;&gt;</c> with an optional display name; a null display
/// name leaves it out so the network can supply the caller name (CNAM).
/// </para>
/// <para>
/// An anonymous call has the From <c>"Anonymous" &lt;sip:anonymous@anonymous.invalid&gt;</c> and <c>Privacy: id</c> (RFC 3323
/// section 4.1.1.3, RFC 3325 section 9.3); with <c>assertIdentity</c> its real identity still travels in
/// <c>P-Asserted-Identity</c> to a trusted trunk, which removes it before the call leaves the trust domain (RFC 3325 section 10.1).
/// </para>
/// <para>
/// A trunk with a <see cref="SipTrunk.Registration"/> but no <see cref="SipTrunk.Outbound"/> part places calls through its
/// registrar: the registrar's host is the target, numbers are written as dialed, and the address of record is the From.
/// The From has no tag; the SIP stack adds it.
/// </para>
/// </remarks>
public sealed record SipOutboundAddressing
{
    private static readonly SipUri AnonymousUri = SipUri.Create(SipUriScheme.Sip, "anonymous", "anonymous.invalid");

    /// <summary>Gets the Request-URI.</summary>
    public required SipUri RequestUri { get; init; }

    /// <summary>Gets the From, without a tag.</summary>
    public required SipNameAddress From { get; init; }

    /// <summary>Gets the To.</summary>
    public required SipNameAddress To { get; init; }

    /// <summary>Gets the asserted identity to send in <c>P-Asserted-Identity</c>, or null.</summary>
    public SipNameAddress? AssertedIdentity { get; init; }

    /// <summary>Gets whether the call is anonymous: the anonymous From and <c>Privacy: id</c>.</summary>
    public bool Anonymous { get; init; }

    /// <summary>
    /// Gets the extra headers in the order they are added: the trunk's <see cref="SipOutboundTrunk.Headers"/> (except those the
    /// call sets too), the call's headers, then <c>P-Asserted-Identity</c> and <c>Privacy</c>.
    /// </summary>
    public IReadOnlyList<SipHeader> Headers { get; init; } = [];

    /// <summary>Builds the addressing of a call through <paramref name="trunk"/>.</summary>
    /// <param name="trunk">The trunk; it needs an <see cref="SipTrunk.Outbound"/> or <see cref="SipTrunk.Registration"/> part.</param>
    /// <param name="to">The target: a telephone number (<c>+15551234567</c>, <c>tel:+1-555-123-4567</c>) or a <c>sip:</c>/<c>sips:</c> URI.</param>
    /// <param name="from">
    /// The caller ID: a number, which must be one of the trunk's <see cref="SipOutboundTrunk.Numbers"/> when it lists any, or a
    /// SIP user name; null for the trunk's first number, else the registration's address-of-record user.
    /// </param>
    /// <param name="displayName">The From display name, or null for none.</param>
    /// <param name="assertIdentity">Whether to add <c>P-Asserted-Identity</c> with the caller's identity (trusted trunks only).</param>
    /// <param name="anonymous">Whether to hide the caller: the anonymous From and <c>Privacy: id</c>.</param>
    /// <param name="headers">Extra headers for this call, or null; reserved headers are refused.</param>
    /// <exception cref="ArgumentException">The trunk cannot place calls, the target or caller ID is malformed or not allowed, or a header is reserved or conflicts.</exception>
    public static SipOutboundAddressing Create(
        SipTrunk trunk,
        string to,
        string? from = null,
        string? displayName = null,
        bool assertIdentity = false,
        bool anonymous = false,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(trunk);
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        SipOutboundTrunk? outbound = trunk.Outbound;
        SipTrunkRegistration? registration = trunk.Registration;
        if (outbound is null && registration is null)
        {
            throw new ArgumentException($"Trunk '{trunk.Name}' has no Outbound or Registration part, so it cannot place calls.", nameof(trunk));
        }

        if (displayName is not null && (displayName.Length == 0 || displayName.Any(char.IsControl)))
        {
            throw new ArgumentException("The display name must be non-empty text without control characters; pass null for none.", nameof(displayName));
        }

        PhoneNumberFormat format = outbound?.NumberFormat ?? PhoneNumberFormat.AsDialed;
        bool userPhone = outbound?.UserEqualsPhone == true;
        (SipUriScheme scheme, string host, int? port) = Target(trunk, outbound, registration);

        SipUri requestUri;
        SipUri toUri;
        string target = to.Trim();
        if (target.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
        {
            if (!SipUri.TryParse(target, out SipUri? uri) || !uri.IsSip || SipTrunkValidation.IsUnspecified(uri))
            {
                throw new ArgumentException($"'{to}' is not a valid sip or sips URI.", nameof(to));
            }

            if (uri.Headers.Count != 0)
            {
                throw new ArgumentException($"'{to}' carries URI headers, which a Request-URI may not (RFC 3261 section 19.1.5).", nameof(to));
            }

            requestUri = uri;
            toUri = WithoutRoutingParameters(uri);
        }
        else
        {
            if (!PhoneNumber.TryParse(target, out PhoneNumber? number))
            {
                throw new ArgumentException($"'{to}' is neither a telephone number nor a sip or sips URI.", nameof(to));
            }

            string user = FormatNumber(number, format, trunk.DefaultCountryCode, nameof(to));
            SipParameters identity = userPhone ? SipParameters.Empty.With("user", "phone") : SipParameters.Empty;
            SipParameters routing = outbound?.Transport is { } transport ? identity.With("transport", TransportName(transport)) : identity;
            requestUri = SipUri.Create(scheme, user, host, port, routing);
            toUri = SipUri.Create(scheme, user, host, port, identity);
        }

        SipNameAddress? callerAddress = Caller(trunk, outbound, registration, from, format, userPhone, displayName, assertIdentity || !anonymous);
        SipNameAddress fromAddress = anonymous ? new SipNameAddress(AnonymousUri, "Anonymous") : callerAddress!;
        SipNameAddress? asserted = assertIdentity ? callerAddress : null;

        IReadOnlyDictionary<string, string> callHeaders = headers ?? new Dictionary<string, string>();
        SipOutboundTrunk.ValidateHeaders(callHeaders, "The call", nameof(headers));
        var list = new List<SipHeader>();
        if (outbound is not null)
        {
            foreach (KeyValuePair<string, string> header in outbound.Headers)
            {
                if (!ContainsName(callHeaders, header.Key))
                {
                    list.Add(new SipHeader(header.Key, header.Value));
                }
            }
        }

        foreach (KeyValuePair<string, string> header in callHeaders)
        {
            list.Add(new SipHeader(header.Key, header.Value));
        }

        if (asserted is not null)
        {
            if (list.Exists(header => IsName(header.Name, SipHeaderNames.PAssertedIdentity)))
            {
                throw new ArgumentException("P-Asserted-Identity is set both by assertIdentity and by a header.", nameof(headers));
            }

            list.Add(new SipHeader(SipHeaderNames.PAssertedIdentity, asserted.ToString()));
        }

        if (anonymous)
        {
            if (list.Exists(header => IsName(header.Name, SipHeaderNames.Privacy)))
            {
                throw new ArgumentException("Privacy is set both by anonymous and by a header.", nameof(headers));
            }

            list.Add(new SipHeader(SipHeaderNames.Privacy, "id"));
        }

        return new SipOutboundAddressing
        {
            RequestUri = requestUri,
            From = fromAddress,
            To = new SipNameAddress(toUri),
            AssertedIdentity = asserted,
            Anonymous = anonymous,
            Headers = list
        };
    }

    /// <summary>Adds <see cref="Headers"/> to an INVITE built from this addressing.</summary>
    /// <param name="request">The request.</param>
    public void ApplyHeaders(SipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (SipHeader header in Headers)
        {
            request.Headers.Add(header.Name, header.Value);
        }
    }

    private static (SipUriScheme Scheme, string Host, int? Port) Target(SipTrunk trunk, SipOutboundTrunk? outbound, SipTrunkRegistration? registration)
    {
        if (outbound is not null)
        {
            if (!SipTrunkValidation.IsHost(outbound.Address, allowPort: true, out SipUri? address))
            {
                throw new ArgumentException($"Trunk '{trunk.Name}': Outbound.Address '{outbound.Address}' is not host[:port].", nameof(trunk));
            }

            return (SipUriScheme.Sip, address.Host, address.Port);
        }

        SipUri registrar = registration!.Registrar;
        return (registrar.Scheme, registrar.Host, registrar.Port);
    }

    // The caller's address (From, and P-Asserted-Identity when asserted), or null when the call is anonymous and nothing needs it.
    private static SipNameAddress? Caller(
        SipTrunk trunk,
        SipOutboundTrunk? outbound,
        SipTrunkRegistration? registration,
        string? from,
        PhoneNumberFormat format,
        bool userPhone,
        string? displayName,
        bool required)
    {
        string? caller = from?.Trim();
        if (caller is { Length: 0 })
        {
            throw new ArgumentException("The caller ID must not be empty; pass null for the trunk's default.", nameof(from));
        }

        SipUri? aor = registration?.AddressOfRecord.Uri;
        if (caller is null)
        {
            if (outbound is { Numbers.Count: > 0 })
            {
                caller = outbound.Numbers[0];
            }
            else if (aor is not null)
            {
                return new SipNameAddress(SipUri.Create(aor.Scheme, aor.User, aor.Host, aor.Port), displayName);
            }
            else if (required)
            {
                throw new ArgumentException(
                    $"Trunk '{trunk.Name}' lists no caller ID: pass the caller or set Outbound.Numbers.", nameof(from));
            }
            else
            {
                return null;
            }
        }

        string host = outbound?.FromHost ?? aor?.Host ?? Target(trunk, outbound, registration).Host;
        SipUriScheme scheme = aor?.Scheme ?? SipUriScheme.Sip;
        string user;
        SipParameters parameters = SipParameters.Empty;
        if (PhoneNumber.TryParse(caller, out PhoneNumber? number))
        {
            if (outbound is { Numbers.Count: > 0 } &&
                !outbound.Numbers.Any(listed => PhoneNumber.TryParse(listed, out PhoneNumber? allowed) && allowed.Matches(number, trunk.DefaultCountryCode)))
            {
                throw new ArgumentException($"The caller ID '{caller}' is not one of trunk '{trunk.Name}''s numbers.", nameof(from));
            }

            user = FormatNumber(number, format, trunk.DefaultCountryCode, nameof(from));
            if (userPhone)
            {
                parameters = parameters.With("user", "phone");
            }
        }
        else
        {
            if (outbound is { Numbers.Count: > 0 })
            {
                throw new ArgumentException($"The caller ID '{caller}' is not one of trunk '{trunk.Name}''s numbers.", nameof(from));
            }

            if (caller.AsSpan().ContainsAny("@:;?<>\" \t\r\n") || caller.Any(char.IsControl))
            {
                throw new ArgumentException($"The caller ID '{caller}' is neither a telephone number nor a SIP user name.", nameof(from));
            }

            user = caller;
        }

        return new SipNameAddress(SipUri.Create(scheme, user, host, null, parameters), displayName);
    }

    private static string FormatNumber(PhoneNumber number, PhoneNumberFormat format, string? defaultCountryCode, string paramName) =>
        number.TryFormat(format, defaultCountryCode, out string? text)
            ? text
            : throw new ArgumentException(
                $"The number '{number}' has no {format} form; dial it as a SIP URI or through a trunk with PhoneNumberFormat.AsDialed.", paramName);

    // The To is the Request-URI without routing parameters (transport, maddr, lr, ttl, method) or URI headers.
    private static SipUri WithoutRoutingParameters(SipUri uri)
    {
        SipUri result = uri;
        foreach (SipParameter parameter in uri.Parameters)
        {
            if (!parameter.Name.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                result = result.WithoutParameter(parameter.Name);
            }
        }

        return result;
    }

    private static string TransportName(SipTransportProtocol transport) => transport switch
    {
        SipTransportProtocol.Udp => "udp",
        SipTransportProtocol.Tcp => "tcp",
        SipTransportProtocol.Tls => "tls",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, "The transport is not defined.")
    };

    private static bool ContainsName(IReadOnlyDictionary<string, string> headers, string name)
    {
        foreach (string key in headers.Keys)
        {
            if (IsName(key, name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
