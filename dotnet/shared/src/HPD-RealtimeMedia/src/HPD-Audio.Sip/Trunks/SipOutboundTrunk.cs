#nullable enable

using System.Collections.Frozen;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// Where our calls through a trunk go: the provider's address and transport, the credentials answering its challenges, the
/// caller IDs we may present, how numbers are written, extra headers, and the provider's limits.
/// </summary>
/// <remarks>
/// <para>
/// A number is dialed as <c>sip:&lt;number&gt;@&lt;Address&gt;[;transport=...][;user=phone]</c> with the number written in
/// <see cref="NumberFormat"/> (Twilio requires <c>sip:+E164@{trunk}.pstn.twilio.com</c> and drops other requests); the From is
/// <c>&lt;sip:&lt;caller&gt;@&lt;FromHost&gt;&gt;</c> with an optional display name, and the To is the Request-URI without its
/// routing parameters (<see cref="SipOutboundAddressing"/>). A dial target may also be a full SIP URI; the trunk then supplies
/// routing, credentials, and limits.
/// </para>
/// <para>
/// Providers limit calls per second (Twilio 1 by default and 503 "Trunk CPS limit exceeded" above it; Vonage 3; Plivo 1,
/// rejected rather than queued) and concurrent calls; <see cref="MaxCallsPerSecond"/> and <see cref="MaxConcurrentCalls"/>
/// pace our calls below those limits (<see cref="SipCallLimiter"/>).
/// </para>
/// </remarks>
public sealed record SipOutboundTrunk
{
    /// <summary>The headers the SIP stack writes itself, which <see cref="Headers"/> may not set.</summary>
    private static readonly FrozenSet<string> ReservedHeaders = new[]
    {
        SipHeaderNames.Via, SipHeaderNames.From, SipHeaderNames.To, SipHeaderNames.CallId, SipHeaderNames.CSeq,
        SipHeaderNames.Contact, SipHeaderNames.Route, SipHeaderNames.RecordRoute, SipHeaderNames.MaxForwards,
        SipHeaderNames.Authorization, SipHeaderNames.ProxyAuthorization,
        // Compact forms (RFC 3261 section 7.3.3): v, f, t, i, m, l, c, e.
        "v", "f", "t", "i", "m", "l", "c", "e"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the provider's SIP address: a host name or IP address with an optional port, such as
    /// <c>acme.pstn.twilio.com</c>, <c>sip.telnyx.com:5061</c>, or <c>[2001:db8::10]:5060</c>; no scheme, user, or parameters.
    /// </summary>
    public required string Address { get; init; }

    /// <summary>
    /// Gets the transport to the provider, or null (the default) for RFC 3263 selection (NAPTR, then SRV, then UDP). When set,
    /// number Request-URIs carry <c>;transport=</c>. Twilio takes TLS on 5061 to the same host name, without <c>sips:</c>.
    /// </summary>
    public SipTransportProtocol? Transport { get; init; }

    /// <summary>Gets the credentials answering the provider's 401/407 challenges, or null when the provider authorizes us by address.</summary>
    public SipCredentials? Credentials { get; init; }

    /// <summary>
    /// Gets the caller IDs this trunk may present. When the list is not empty, a call's caller ID must be one of them, and the
    /// first is the default. Providers refuse caller IDs the account does not own or has not verified (Twilio: 403).
    /// </summary>
    public IReadOnlyList<string> Numbers { get; init; } = [];

    /// <summary>Gets the host written in the From URI, or null for the host of <see cref="Address"/>.</summary>
    public string? FromHost { get; init; }

    /// <summary>
    /// Gets how numbers are written in the Request-URI, To, and From. The default is <see cref="PhoneNumberFormat.E164WithPlus"/>,
    /// what Twilio Elastic SIP Trunking requires in the Request-URI (<c>sip:+E164@{trunk}.pstn.twilio.com</c>, else the request
    /// is dropped); <see cref="PhoneNumberFormat.E164"/> is the form without the plus some providers use, and
    /// <see cref="PhoneNumberFormat.AsDialed"/> keeps PBX extensions, short codes, and prefixed dial plans as dialed.
    /// </summary>
    public PhoneNumberFormat NumberFormat { get; init; } = PhoneNumberFormat.E164WithPlus;

    /// <summary>Gets whether number URIs carry <c>;user=phone</c> (RFC 3261 section 19.1.6). Off by default.</summary>
    public bool UserEqualsPhone { get; init; }

    /// <summary>Gets the proxies calls are sent through (preloaded Route, RFC 3261 section 8.1.2), in order; empty for none.</summary>
    public IReadOnlyList<SipUri> OutboundProxy { get; init; } = [];

    /// <summary>
    /// Gets headers added to every INVITE through this trunk, such as <c>X-</c> headers a provider reads. Headers the stack
    /// owns (Via, From, To, Call-ID, CSeq, Contact, Route, Record-Route, Max-Forwards, Authorization, Proxy-Authorization,
    /// Content-*, and their compact forms) are refused; a header listed both here and on a call takes the call's value.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Gets the most calls through this trunk at once, or null for no limit. A call over the limit fails with <c>busy</c>.</summary>
    public int? MaxConcurrentCalls { get; init; }

    /// <summary>
    /// Gets the most new calls per second through this trunk, or null for no limit (Twilio's default is 1, Vonage 3, Plivo 1).
    /// Calls start at least <c>1 / MaxCallsPerSecond</c> seconds apart; a call waits up to <see cref="CallsPerSecondWait"/>
    /// for its turn, then fails with <c>busy</c>.
    /// </summary>
    public double? MaxCallsPerSecond { get; init; }

    /// <summary>Gets how long a call waits for a calls-per-second slot before failing with <c>busy</c>. The default is 10 seconds; zero fails at once.</summary>
    public TimeSpan CallsPerSecondWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets whether <paramref name="name"/> is a header the SIP stack writes itself and that configured or per-call headers
    /// may therefore not set: Via, From, To, Call-ID, CSeq, Contact, Route, Record-Route, Max-Forwards, Authorization,
    /// Proxy-Authorization, every Content-* header, and their compact forms.
    /// </summary>
    /// <param name="name">The header name.</param>
    public static bool IsReservedHeader(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ReservedHeaders.Contains(name) || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks extra headers: valid names and values, none reserved, none listed twice.</summary>
    /// <exception cref="ArgumentException">A header is reserved, malformed, or listed twice.</exception>
    internal static void ValidateHeaders(IReadOnlyDictionary<string, string>? headers, string owner, string paramName)
    {
        if (headers is null)
        {
            throw new ArgumentException($"{owner}: Headers must not be null; use an empty dictionary.", paramName);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (string.IsNullOrEmpty(header.Key) || !IsToken(header.Key))
            {
                throw new ArgumentException($"{owner}: '{header.Key}' is not a valid header name.", paramName);
            }

            if (IsReservedHeader(header.Key))
            {
                throw new ArgumentException($"{owner}: the {header.Key} header is written by the SIP stack and cannot be set.", paramName);
            }

            if (header.Value is null || header.Value.AsSpan().ContainsAny("\r\n\0"))
            {
                throw new ArgumentException($"{owner}: the value of {header.Key} must not be null or contain line breaks.", paramName);
            }

            if (!seen.Add(header.Key))
            {
                throw new ArgumentException($"{owner}: the {header.Key} header is listed twice.", paramName);
            }
        }
    }

    /// <summary>Checks the outbound part and throws on the first problem.</summary>
    internal void Validate(string trunk, string? defaultCountryCode = null)
    {
        if (string.IsNullOrEmpty(Address) || Address.Contains("://", StringComparison.Ordinal) ||
            Address.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || Address.StartsWith("sips:", StringComparison.OrdinalIgnoreCase) ||
            !SipTrunkValidation.IsHost(Address, allowPort: true, out _))
        {
            throw new ArgumentException(
                $"Trunk '{trunk}': Outbound.Address must be host[:port] without a scheme, user, or parameters (got '{Address}').",
                "trunk.Outbound.Address");
        }

        if (Transport is { } transport && !Enum.IsDefined(transport))
        {
            throw new ArgumentException($"Trunk '{trunk}': Outbound.Transport is not defined.", "trunk.Outbound.Transport");
        }

        if (Credentials is not null)
        {
            SipTrunkValidation.Credentials(Credentials, trunk, "trunk.Outbound.Credentials");
        }

        SipTrunkValidation.Numbers(Numbers, defaultCountryCode, trunk, "trunk.Outbound.Numbers");
        if (FromHost is not null && !SipTrunkValidation.IsHost(FromHost, allowPort: false, out _))
        {
            throw new ArgumentException($"Trunk '{trunk}': Outbound.FromHost must be a host name or IP address (got '{FromHost}').", "trunk.Outbound.FromHost");
        }

        if (!Enum.IsDefined(NumberFormat))
        {
            throw new ArgumentException($"Trunk '{trunk}': Outbound.NumberFormat is not defined.", "trunk.Outbound.NumberFormat");
        }

        if (OutboundProxy is null)
        {
            throw new ArgumentException($"Trunk '{trunk}': Outbound.OutboundProxy must not be null; use an empty list.", "trunk.Outbound.OutboundProxy");
        }

        foreach (SipUri? proxy in OutboundProxy)
        {
            if (proxy is null || !proxy.IsSip || SipTrunkValidation.IsUnspecified(proxy))
            {
                throw new ArgumentException($"Trunk '{trunk}': every Outbound.OutboundProxy entry must be a sip or sips URI with a usable host.", "trunk.Outbound.OutboundProxy");
            }
        }

        ValidateHeaders(Headers, $"Trunk '{trunk}' Outbound", "trunk.Outbound.Headers");
        if (MaxConcurrentCalls is < 1)
        {
            throw new ArgumentOutOfRangeException("trunk.Outbound.MaxConcurrentCalls", MaxConcurrentCalls, $"Trunk '{trunk}': MaxConcurrentCalls must be at least 1.");
        }

        if (MaxCallsPerSecond is { } cps && (double.IsNaN(cps) || double.IsInfinity(cps) || cps <= 0 || cps > 10_000))
        {
            throw new ArgumentOutOfRangeException("trunk.Outbound.MaxCallsPerSecond", cps, $"Trunk '{trunk}': MaxCallsPerSecond must be above 0 and at most 10000.");
        }

        if (CallsPerSecondWait < TimeSpan.Zero || CallsPerSecondWait > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException("trunk.Outbound.CallsPerSecondWait", CallsPerSecondWait, $"Trunk '{trunk}': CallsPerSecondWait must be from 0 to 1 hour.");
        }
    }

    // token = 1*(alphanum / "-" / "." / "!" / "%" / "*" / "_" / "+" / "`" / "'" / "~") (RFC 3261 section 25.1)
    private static bool IsToken(string text)
    {
        foreach (char c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '!' or '%' or '*' or '_' or '+' or '`' or '\'' or '~'))
            {
                return false;
            }
        }

        return true;
    }
}
