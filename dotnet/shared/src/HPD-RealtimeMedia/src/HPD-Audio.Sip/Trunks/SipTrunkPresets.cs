#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>The edge a Twilio Elastic SIP Trunking termination URI points at (<see cref="SipTrunkPresets.TwilioElasticSipTrunking"/>).</summary>
public enum TwilioSipEdge
{
    /// <summary><c>{name}.pstn.twilio.com</c>: Twilio picks the edge.</summary>
    Default = 0,

    /// <summary><c>{name}.pstn.ashburn.twilio.com</c>, North America Virginia.</summary>
    Ashburn = 1,

    /// <summary><c>{name}.pstn.umatilla.twilio.com</c>, North America Oregon.</summary>
    Umatilla = 2,

    /// <summary><c>{name}.pstn.dublin.twilio.com</c>, Europe Ireland.</summary>
    Dublin = 3,

    /// <summary><c>{name}.pstn.frankfurt.twilio.com</c>, Europe Frankfurt.</summary>
    Frankfurt = 4,

    /// <summary><c>{name}.pstn.singapore.twilio.com</c>, Asia Pacific Singapore.</summary>
    Singapore = 5,

    /// <summary><c>{name}.pstn.tokyo.twilio.com</c>, Asia Pacific Tokyo.</summary>
    Tokyo = 6,

    /// <summary><c>{name}.pstn.sao-paulo.twilio.com</c>, South America São Paulo.</summary>
    SaoPaulo = 7,

    /// <summary><c>{name}.pstn.sydney.twilio.com</c>, Asia Pacific Sydney.</summary>
    Sydney = 8
}

/// <summary>The Telnyx SIP region a trunk uses (<see cref="SipTrunkPresets.Telnyx"/>): its proxy host and signaling addresses.</summary>
public enum TelnyxRegion
{
    /// <summary>United States: <c>sip.telnyx.com</c>.</summary>
    UnitedStates = 0,

    /// <summary>Europe: <c>sip.telnyx.eu</c>.</summary>
    Europe = 1,

    /// <summary>Australia: <c>sip.telnyx.com.au</c>.</summary>
    Australia = 2,

    /// <summary>Canada: <c>sip.telnyx.ca</c>.</summary>
    Canada = 3,

    /// <summary>Middle East: <c>sip.telnyx.me</c>.</summary>
    MiddleEast = 4,

    /// <summary>Asia (in beta at Telnyx): <c>sip.telnyx.asia</c>.</summary>
    Asia = 5
}

/// <summary>
/// Trunks preconfigured for SIP providers from the providers' own documentation: their addresses, transports, source
/// addresses, number format, limits, and media requirements. Every value is overridable with <c>with</c>.
/// </summary>
/// <remarks>
/// <para>
/// Providers change their address ranges and hosts. The values here were read from the providers' documentation on
/// 2026-11-29 (the source of each is noted in the code) and are pinned by a test, so a change is always deliberate. When a
/// provider publishes new ranges before this library follows, override them:
/// <c>trunk with { Inbound = trunk.Inbound! with { AllowedSources = [...] } }</c>.
/// </para>
/// <para>
/// A trunk's <see cref="SipTrunk.Media"/> replaces the endpoint's <see cref="SipEndpointOptions.Calls"/> for the trunk's
/// calls. A preset that must set media (Twilio Secure Trunking) builds on the <c>media</c> argument, so pass the
/// endpoint's call options there to keep their ports, bind address, and timers.
/// </para>
/// </remarks>
public static class SipTrunkPresets
{
    // Twilio, https://www.twilio.com/docs/sip-trunking/ip-addresses, fetched 2026-11-29: the regional signaling addresses
    // to allow ("North America Virginia" ... "South America São Paulo"), ports 5060 UDP/TCP and 5061 TLS.
    private static readonly SipAddressRange[] TwilioRanges =
    [
        SipAddressRange.Parse("54.172.60.0/30"),     // North America Virginia
        SipAddressRange.Parse("54.244.51.0/30"),     // North America Oregon
        SipAddressRange.Parse("54.171.127.192/30"),  // Europe Ireland
        SipAddressRange.Parse("35.156.191.128/30"),  // Europe Frankfurt
        SipAddressRange.Parse("54.65.63.192/30"),    // Asia-Pacific Tokyo
        SipAddressRange.Parse("54.169.127.128/30"),  // Asia-Pacific Singapore
        SipAddressRange.Parse("54.252.254.64/30"),   // Asia-Pacific Sydney
        SipAddressRange.Parse("177.71.206.192/30")   // South America São Paulo
    ];

    /// <summary>
    /// Gets the addresses Twilio Elastic SIP Trunking sends signaling from, one /30 per edge (North America Virginia and
    /// Oregon, Europe Ireland and Frankfurt, Asia-Pacific Tokyo, Singapore, and Sydney, South America São Paulo), as
    /// published by Twilio (fetched 2026-11-29).
    /// </summary>
    public static IReadOnlyList<SipAddressRange> TwilioSignalingAddresses => TwilioRanges;

    /// <summary>
    /// Gets the signaling addresses of a Telnyx SIP region, which Telnyx sends calls from and which an access list must
    /// allow, as published by Telnyx (fetched 2026-11-29). Middle East adds <c>185.246.43.0/24</c>, which Telnyx asks to allow
    /// beside the region's proxies.
    /// </summary>
    /// <param name="region">The region.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="region"/> is not defined.</exception>
    public static IReadOnlyList<SipAddressRange> TelnyxSignalingAddresses(TelnyxRegion region) => RegionFacts(region).Sources;

    /// <summary>
    /// Builds a Twilio Elastic SIP Trunking trunk: calls to the trunk's termination URI and calls from Twilio's signaling
    /// addresses to this endpoint (origination).
    /// </summary>
    /// <remarks>
    /// <para>What the preset sets, from Twilio's documentation (fetched 2026-11-29):</para>
    /// <list type="bullet">
    /// <item><description>Outbound address <c>{terminationName}.pstn.twilio.com</c>, or <c>{terminationName}.pstn.{edge}.twilio.com</c> for a
    /// chosen edge; with <paramref name="secure"/>, port 5061 over TLS (Twilio takes <c>sip:</c> with <c>transport=tls</c>; <c>sips:</c> is not supported).</description></item>
    /// <item><description>Numbers in E.164 with the plus (<see cref="PhoneNumberFormat.E164WithPlus"/>): Twilio rejects other numbers with 400.</description></item>
    /// <item><description>Caller IDs <paramref name="numbers"/>: Twilio accepts only numbers of the account or verified caller IDs.</description></item>
    /// <item><description>One call per second (<see cref="SipOutboundTrunk.MaxCallsPerSecond"/>), Twilio's default per trunk and region; raise it when Twilio raised the trunk's limit.</description></item>
    /// <item><description>Inbound calls only from <see cref="TwilioSignalingAddresses"/>.</description></item>
    /// <item><description>With <paramref name="secure"/> (Twilio Secure Trunking, which rejects unencrypted calls): media encryption required, with the
    /// SDES suites Twilio terminates, <c>AES_CM_128_HMAC_SHA1_80</c> then <c>AES_CM_128_HMAC_SHA1_32</c>, and the codecs Twilio supports by default, PCMU then PCMA.</description></item>
    /// </list>
    /// </remarks>
    /// <param name="name">The trunk's name in this endpoint.</param>
    /// <param name="terminationName">The unique name of the trunk's Termination SIP URI: <c>acme</c> for <c>acme.pstn.twilio.com</c>.</param>
    /// <param name="credentials">The credentials of the trunk's termination credential list, or null when Twilio authorizes this endpoint by its IP address.</param>
    /// <param name="numbers">The caller IDs to present, the first being the default; at least one.</param>
    /// <param name="edge">The edge of the termination URI.</param>
    /// <param name="secure">Whether the trunk uses Secure Trunking: TLS signaling and SRTP media.</param>
    /// <param name="media">The call options the preset builds on for <paramref name="secure"/>, normally the endpoint's <see cref="SipEndpointOptions.Calls"/>; or null. Without <paramref name="secure"/> they are the trunk's media with the codecs Twilio supports.</param>
    /// <returns>The trunk.</returns>
    /// <exception cref="ArgumentException">A name is empty or not a host label, or no caller ID is given.</exception>
    public static SipTrunk TwilioElasticSipTrunking(
        string name,
        string terminationName,
        SipCredentials? credentials,
        IReadOnlyList<string> numbers,
        TwilioSipEdge edge = TwilioSipEdge.Default,
        bool secure = false,
        SipAudioCallOptions? media = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(numbers);
        if (string.IsNullOrWhiteSpace(terminationName) || terminationName.Contains('.', StringComparison.Ordinal) ||
            !SipTrunkValidation.IsHost(terminationName + ".pstn.twilio.com", allowPort: false, out _))
        {
            throw new ArgumentException(
                $"'{terminationName}' is not the name of a Twilio termination URI: pass 'acme' for acme.pstn.twilio.com.", nameof(terminationName));
        }

        if (numbers.Count == 0)
        {
            throw new ArgumentException("Twilio accepts only caller IDs of the account or verified ones: list at least one.", nameof(numbers));
        }

        // Twilio, https://www.twilio.com/docs/sip-trunking, fetched 2026-11-29: termination URI {example}.pstn.twilio.com and
        // the localized form {example}.pstn.<edge>.twilio.com.
        string host = edge switch
        {
            TwilioSipEdge.Default => terminationName + ".pstn.twilio.com",
            TwilioSipEdge.Ashburn => terminationName + ".pstn.ashburn.twilio.com",
            TwilioSipEdge.Umatilla => terminationName + ".pstn.umatilla.twilio.com",
            TwilioSipEdge.Dublin => terminationName + ".pstn.dublin.twilio.com",
            TwilioSipEdge.Frankfurt => terminationName + ".pstn.frankfurt.twilio.com",
            TwilioSipEdge.Singapore => terminationName + ".pstn.singapore.twilio.com",
            TwilioSipEdge.Tokyo => terminationName + ".pstn.tokyo.twilio.com",
            TwilioSipEdge.SaoPaulo => terminationName + ".pstn.sao-paulo.twilio.com",
            TwilioSipEdge.Sydney => terminationName + ".pstn.sydney.twilio.com",
            _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, "The Twilio edge is not defined.")
        };

        // Twilio, https://www.twilio.com/docs/sip-trunking/codecs, fetched 2026-11-29: PCMU and PCMA by default, PCMU first.
        RtpAudioCodec[] codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()];
        SipAudioCallOptions? trunkMedia = media is null ? null : media with { Codecs = codecs };
        if (secure)
        {
            // Twilio, https://www.twilio.com/docs/sip-trunking (Secure Trunking), fetched 2026-11-29: termination SRTP suites
            // AES_CM_128_HMAC_SHA1_80 then AES_CM_128_HMAC_SHA1_32, no MKI; non-encrypted calls are rejected.
            trunkMedia = (trunkMedia ?? new SipAudioCallOptions()) with
            {
                Codecs = codecs,
                Encryption = SipMediaEncryption.Required,
                CryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32]
            };
        }

        return new SipTrunk
        {
            Name = name,
            Inbound = new SipInboundTrunk { AllowedSources = TwilioRanges },
            Outbound = new SipOutboundTrunk
            {
                // Twilio, https://www.twilio.com/docs/sip-trunking (Secure Trunking), fetched 2026-11-29: TLS 1.2+ on 5061.
                Address = secure ? host + ":5061" : host,
                Transport = secure ? SipTransportProtocol.Tls : null,
                Credentials = credentials,
                Numbers = numbers,
                // Twilio, https://www.twilio.com/docs/sip-trunking, fetched 2026-11-29: numbers in E.164 with '+', else 400.
                NumberFormat = PhoneNumberFormat.E164WithPlus,
                // Twilio, https://www.twilio.com/docs/sip-trunking/cps-trunk-termination, fetched 2026-11-29: 1 CPS per trunk
                // per region by default.
                MaxCallsPerSecond = 1
            },
            Media = trunkMedia
        };
    }

    /// <summary>
    /// Builds a Telnyx trunk for a credential connection: calls through the region's SIP proxy with digest credentials,
    /// and calls from the region's signaling addresses; with <paramref name="register"/>, the connection's registration
    /// too, so Telnyx delivers calls to this endpoint's registered contact.
    /// </summary>
    /// <remarks>
    /// <para>What the preset sets, from Telnyx's documentation (fetched 2026-11-29):</para>
    /// <list type="bullet">
    /// <item><description>Outbound address: the region's proxy (<c>sip.telnyx.com</c> for the United States), resolved with NAPTR and SRV.</description></item>
    /// <item><description>Numbers in E.164 with the plus (<see cref="PhoneNumberFormat.E164WithPlus"/>), the format Telnyx supports by default; set
    /// <see cref="SipOutboundTrunk.NumberFormat"/> when the connection allows other formats.</description></item>
    /// <item><description>At most 20 calls per second, Telnyx's limit per source address or SIP user name.</description></item>
    /// <item><description>The <c>X-Telnyx-Username</c> header with the user name, which Telnyx reads during digest authentication when the Contact does not carry it.</description></item>
    /// <item><description>Inbound calls only from <see cref="TelnyxSignalingAddresses"/> of the region.</description></item>
    /// <item><description>With <paramref name="register"/>: a registration of <c>sip:{user}@{proxy}</c> at the region's proxy.</description></item>
    /// </list>
    /// <para>
    /// Telnyx's documentation states no default codec order, so the preset sets no media: <paramref name="media"/>, when
    /// given, becomes the trunk's media as it is.
    /// </para>
    /// </remarks>
    /// <param name="name">The trunk's name in this endpoint.</param>
    /// <param name="credentials">The connection's user name and password.</param>
    /// <param name="numbers">The caller IDs to present, the first being the default; may be empty to pass the caller ID per call.</param>
    /// <param name="region">The connection's SIP region.</param>
    /// <param name="register">Whether to register at the region's proxy to receive the connection's calls.</param>
    /// <param name="media">The trunk's call options, or null for the endpoint's.</param>
    /// <returns>The trunk.</returns>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="region"/> is not defined.</exception>
    public static SipTrunk Telnyx(
        string name,
        SipCredentials credentials,
        IReadOnlyList<string> numbers,
        TelnyxRegion region = TelnyxRegion.UnitedStates,
        bool register = false,
        SipAudioCallOptions? media = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(numbers);
        (string host, SipAddressRange[] sources) = RegionFacts(region);
        return new SipTrunk
        {
            Name = name,
            Inbound = new SipInboundTrunk { AllowedSources = sources },
            Outbound = new SipOutboundTrunk
            {
                // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29: the regional FQDN supports A, SRV and NAPTR records;
                // UDP and TCP on 5060, TLS on 5061, identical across regions.
                Address = host,
                Credentials = credentials,
                Numbers = numbers,
                // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29: destination numbers in +E.164 are supported by default.
                NumberFormat = PhoneNumberFormat.E164WithPlus,
                // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29: outbound calls from one IP address or SIP user name
                // are limited to 20 calls per second.
                MaxCallsPerSecond = 20,
                // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29: the user name goes in the Contact of the first INVITE
                // during digest authentication, or else in X-Telnyx-Username.
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Telnyx-Username"] = credentials.UserName }
            },
            // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29: credential connections register with the user name and
            // password at sip:sip.telnyx.com:5060 (or any regional FQDN) before receiving calls.
            Registration = register
                ? new SipTrunkRegistration
                {
                    Registrar = SipUri.Create(SipUriScheme.Sip, null, host),
                    AddressOfRecord = new SipNameAddress(SipUri.Create(SipUriScheme.Sip, credentials.UserName, host)),
                    Credentials = credentials
                }
                : null,
            Media = media
        };
    }

    // Telnyx, https://sip.telnyx.com/ ("Telnyx SIP Regions": Region | FQDN | IP Address 1 | IP Address 2), fetched 2026-11-29.
    private static (string Host, SipAddressRange[] Sources) RegionFacts(TelnyxRegion region) => region switch
    {
        TelnyxRegion.UnitedStates => ("sip.telnyx.com", [SipAddressRange.Parse("192.76.120.10"), SipAddressRange.Parse("64.16.250.10")]),
        TelnyxRegion.Europe => ("sip.telnyx.eu", [SipAddressRange.Parse("185.246.41.140"), SipAddressRange.Parse("185.246.41.141")]),
        TelnyxRegion.Australia => ("sip.telnyx.com.au", [SipAddressRange.Parse("103.115.244.145"), SipAddressRange.Parse("103.115.244.146")]),
        TelnyxRegion.Canada => ("sip.telnyx.ca", [SipAddressRange.Parse("192.76.120.31"), SipAddressRange.Parse("64.16.250.13")]),
        // Middle East: "also allow-list 185.246.43.0/24 in addition to the proxy IPs listed above."
        TelnyxRegion.MiddleEast => ("sip.telnyx.me", [SipAddressRange.Parse("185.246.42.128"), SipAddressRange.Parse("185.246.42.129"), SipAddressRange.Parse("185.246.43.0/24")]),
        TelnyxRegion.Asia => ("sip.telnyx.asia", [SipAddressRange.Parse("103.115.244.158"), SipAddressRange.Parse("103.115.244.159")]),
        _ => throw new ArgumentOutOfRangeException(nameof(region), region, "The Telnyx region is not defined.")
    };
}
