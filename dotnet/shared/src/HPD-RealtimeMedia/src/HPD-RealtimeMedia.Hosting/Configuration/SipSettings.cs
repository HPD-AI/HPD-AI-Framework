#nullable enable

namespace HPD.RealtimeMedia.Hosting;

// The settings types mirror the configuration schema, with text and lists only: they exist for binding, carry no behavior,
// and are mapped to the option records (which hold addresses, ranges, URIs, and durations the binder cannot fill). Every
// scalar is text, so a bad value is reported with its configuration key rather than by the binder.

/// <summary>
/// The configuration of a SIP endpoint (<c>AddSip(configuration.GetSection("Sip"))</c>). Durations are written
/// <c>hh:mm:ss</c>; addresses are IP addresses; enumerations are names, in any case.
/// </summary>
public sealed class SipSettings
{
    /// <summary>Gets or sets the endpoint's name in logs, metrics, and health checks. Default <c>sip</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the address and port the listeners bind, such as <c>0.0.0.0:5060</c>. Default <c>0.0.0.0:5060</c>.</summary>
    public string? Listen { get; set; }

    /// <summary>Gets or sets the transports to listen on: <c>Udp</c>, <c>Tcp</c>, <c>Tls</c>. Default <c>Udp</c> and <c>Tcp</c>.</summary>
    public List<string> Transports { get; set; } = [];

    /// <summary>Gets or sets the TLS listener's port. Default 5061 when <see cref="Listen"/> is on 5060, else the same port.</summary>
    public string? TlsPort { get; set; }

    /// <summary>Gets or sets the TLS server certificate, required with the <c>Tls</c> transport.</summary>
    public SipTlsSettings? Tls { get; set; }

    /// <summary>Gets or sets the endpoint's one public address, an IP address or host name (<c>SipEndpointOptions.PublicAddress</c>).</summary>
    public string? PublicAddress { get; set; }

    /// <summary>Gets or sets whether calls that match no trunk are accepted. Default false.</summary>
    public string? AcceptCallsWithoutTrunk { get; set; }

    /// <summary>Gets or sets how long a call may ring. Default 00:01:00.</summary>
    public string? RingingTimeout { get; set; }

    /// <summary>Gets or sets the longest call.</summary>
    public string? MaxCallDuration { get; set; }

    /// <summary>Gets or sets how long the incoming-call and transfer hooks may take. Default 00:00:10.</summary>
    public string? DecisionTimeout { get; set; }

    /// <summary>Gets or sets the default realm of digest challenges. Default <c>hpd</c>.</summary>
    public string? DigestRealm { get; set; }

    /// <summary>Gets or sets the base64 key (at least 32 bytes) that signs digest nonces, shared by every server of a farm. A secret.</summary>
    public string? DigestKey { get; set; }

    /// <summary>Gets or sets whether Information logs name callers and called parties. Default false.</summary>
    public string? LogCallerIdentity { get; set; }

    /// <summary>Gets or sets the per-source limits on digest challenges and failed credentials.</summary>
    public SipAuthenticationLimitSettings? AuthenticationLimits { get; set; }

    /// <summary>Gets or sets the media of calls without a trunk and of trunks without their own media.</summary>
    public SipMediaSettings? Media { get; set; }

    /// <summary>Gets or sets the trunks: providers and PBXs that send calls to the endpoint and carry its calls.</summary>
    public List<SipTrunkSettings> Trunks { get; set; } = [];
}

/// <summary>The TLS server certificate of a SIP endpoint: a PEM certificate and key, or a PKCS#12 file.</summary>
public sealed class SipTlsSettings
{
    /// <summary>Gets or sets the path of the certificate: PEM with <see cref="KeyPath"/>, otherwise PKCS#12 (<c>.pfx</c>).</summary>
    public string? CertificatePath { get; set; }

    /// <summary>Gets or sets the path of the PEM private key, or null for a PKCS#12 certificate.</summary>
    public string? KeyPath { get; set; }

    /// <summary>Gets or sets the password of the PKCS#12 file or of the encrypted PEM key. A secret.</summary>
    public string? Password { get; set; }

    /// <summary>Gets or sets whether clients must present a certificate. Default false.</summary>
    public string? RequireClientCertificate { get; set; }
}

/// <summary>The per-source authentication limits of a SIP endpoint.</summary>
public sealed class SipAuthenticationLimitSettings
{
    /// <summary>Gets or sets how many unauthenticated or failed INVITEs a source may send within <see cref="Window"/>. Default 32.</summary>
    public string? MaxFailures { get; set; }

    /// <summary>Gets or sets the window failures are counted in. Default 00:00:30.</summary>
    public string? Window { get; set; }

    /// <summary>Gets or sets how many sources are tracked at most. Default 16384.</summary>
    public string? MaxSources { get; set; }
}

/// <summary>The media keys every RTP call kind shares.</summary>
public class RtpMediaSettings
{
    /// <summary>Gets or sets the UDP port range of media sockets, such as <c>10000-20000</c>.</summary>
    public string? Ports { get; set; }

    /// <summary>Gets or sets the local address media sockets bind. Default <c>0.0.0.0</c>.</summary>
    public string? BindAddress { get; set; }

    /// <summary>Gets or sets the address media is advertised at in SDP.</summary>
    public string? AdvertisedAddress { get; set; }

    /// <summary>Gets or sets the codecs in preference order: <c>Opus</c>, <c>PCMU</c>, <c>PCMA</c>, <c>L16</c>.</summary>
    public List<string> Codecs { get; set; } = [];

    /// <summary>Gets or sets the RTCP report interval. Default 00:00:05.</summary>
    public string? RtcpInterval { get; set; }

    /// <summary>Gets or sets whether RFC 4733 telephone events are negotiated. Default true.</summary>
    public string? TelephoneEvents { get; set; }

    /// <summary>Gets or sets whether DTMF tones in the audio are detected. Default false.</summary>
    public string? DetectInBandDtmf { get; set; }

    /// <summary>Gets or sets how many inbound frames a call queues for its handler. Default 50.</summary>
    public string? InboundFrameCapacity { get; set; }

    /// <summary>Gets or sets the resampler quality: <c>Standard</c> or <c>LowLatency</c>.</summary>
    public string? ResamplerQuality { get; set; }

    /// <summary>Gets or sets the jitter buffer of received audio.</summary>
    public JitterBufferSettings? JitterBuffer { get; set; }
}

/// <summary>The jitter buffer of received audio.</summary>
public sealed class JitterBufferSettings
{
    /// <summary>Gets or sets whether received audio goes through a jitter buffer.</summary>
    public string? Enabled { get; set; }

    /// <summary>Gets or sets the smallest delay. Default 00:00:00.020.</summary>
    public string? MinDelay { get; set; }

    /// <summary>Gets or sets the largest delay. Default 00:00:00.200.</summary>
    public string? MaxDelay { get; set; }

    /// <summary>Gets or sets the delay to start with. Default 00:00:00.060.</summary>
    public string? InitialDelay { get; set; }

    /// <summary>Gets or sets whether the delay adapts to the measured jitter. Default true.</summary>
    public string? Adaptive { get; set; }

    /// <summary>Gets or sets how long without packets resets the buffer. Default 00:00:00.500.</summary>
    public string? IdleTimeout { get; set; }
}

/// <summary>The media of SIP calls (<c>SipAudioCallOptions</c>).</summary>
public sealed class SipMediaSettings : RtpMediaSettings
{
    /// <summary>Gets or sets SRTP with SDES keys: <c>Off</c>, <c>BestEffort</c>, or <c>Required</c>. Default <c>Off</c>.</summary>
    public string? Encryption { get; set; }

    /// <summary>Gets or sets the SDES suites offered, in preference order, such as <c>AesCm128HmacSha1_80</c>.</summary>
    public List<string> CryptoSuites { get; set; } = [];

    /// <summary>Gets or sets whether keys may travel over signaling that is not TLS. Default false.</summary>
    public string? AllowKeysOverInsecureSignaling { get; set; }

    /// <summary>Gets or sets the packet time. Default 00:00:00.020.</summary>
    public string? PacketTime { get; set; }

    /// <summary>Gets or sets whether comfort noise is negotiated. Default false.</summary>
    public string? ComfortNoise { get; set; }

    /// <summary>Gets or sets how this side holds a call: <c>SendOnly</c>, <c>LegacyZeroAddress</c>, or <c>Inactive</c>.</summary>
    public string? HoldStyle { get; set; }

    /// <summary>Gets or sets what is sent when the handler sends nothing: <c>None</c>, <c>Silence</c>, or <c>ComfortNoise</c>.</summary>
    public string? IdleFill { get; set; }

    /// <summary>Gets or sets the longest call of these media options.</summary>
    public string? MaxCallDuration { get; set; }

    /// <summary>Gets or sets whether SIP INFO DTMF is received. Default true.</summary>
    public string? ReceiveInfoDtmf { get; set; }

    /// <summary>Gets or sets whether 3xx redirects of outbound calls are followed. Default true.</summary>
    public string? FollowRedirects { get; set; }
}

/// <summary>
/// One trunk of a SIP endpoint. With <see cref="Preset"/>, the preset builds the trunk from the provider's published facts and
/// every key set here overrides the preset's value. Without one, the keys that are set decide the trunk's parts: an outbound
/// part with <see cref="Address"/>, an inbound part with any inbound key, a registration with <see cref="Registrar"/>.
/// </summary>
public sealed class SipTrunkSettings
{
    /// <summary>Gets or sets the trunk's name, unique among the endpoint's trunks. Required.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the provider preset: <c>Twilio</c> (Elastic SIP Trunking) or <c>Telnyx</c>.</summary>
    public string? Preset { get; set; }

    /// <summary>Gets or sets the Twilio termination URI's name: <c>acme</c> for <c>acme.pstn.twilio.com</c> (Twilio preset).</summary>
    public string? TerminationName { get; set; }

    /// <summary>Gets or sets the Twilio edge, such as <c>Dublin</c> (Twilio preset). Default <c>Default</c>.</summary>
    public string? Edge { get; set; }

    /// <summary>Gets or sets whether the trunk uses Twilio Secure Trunking, TLS and SRTP (Twilio preset). Default false.</summary>
    public string? Secure { get; set; }

    /// <summary>Gets or sets the Telnyx SIP region, such as <c>Europe</c> (Telnyx preset). Default <c>UnitedStates</c>.</summary>
    public string? Region { get; set; }

    /// <summary>Gets or sets whether to register at the Telnyx proxy to receive calls (Telnyx preset). Default false.</summary>
    public string? Register { get; set; }

    /// <summary>Gets or sets where calls through the trunk go: a host or address with an optional port.</summary>
    public string? Address { get; set; }

    /// <summary>Gets or sets the transport of calls through the trunk: <c>Udp</c>, <c>Tcp</c>, or <c>Tls</c>.</summary>
    public string? Transport { get; set; }

    /// <summary>Gets or sets the user name of the trunk's digest credentials (outbound calls and registration).</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the password of the trunk's digest credentials. A secret.</summary>
    public string? Password { get; set; }

    /// <summary>Gets or sets the realm of the trunk's digest credentials. Default any realm.</summary>
    public string? Realm { get; set; }

    /// <summary>Gets or sets the trunk's numbers: the caller IDs of its outbound calls, the first being the default.</summary>
    public List<string> Numbers { get; set; } = [];

    /// <summary>Gets or sets how outbound numbers are written: <c>E164WithPlus</c>, <c>E164</c>, or <c>AsDialed</c>.</summary>
    public string? NumberFormat { get; set; }

    /// <summary>Gets or sets the host of outbound From URIs.</summary>
    public string? FromHost { get; set; }

    /// <summary>Gets or sets whether outbound URIs carry <c>user=phone</c>. Default false.</summary>
    public string? UserEqualsPhone { get; set; }

    /// <summary>Gets or sets the proxies outbound calls are routed through, as SIP URIs.</summary>
    public List<string> OutboundProxy { get; set; } = [];

    /// <summary>Gets or sets headers added to outbound INVITEs.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets how many calls the trunk carries at once.</summary>
    public string? MaxConcurrentCalls { get; set; }

    /// <summary>Gets or sets how many calls per second the trunk starts.</summary>
    public string? MaxCallsPerSecond { get; set; }

    /// <summary>Gets or sets how long an outbound call waits for its calls-per-second start. Default 00:00:10.</summary>
    public string? CallsPerSecondWait { get; set; }

    /// <summary>Gets or sets the addresses and CIDR blocks inbound calls may come from.</summary>
    public List<string> AllowedSources { get; set; } = [];

    /// <summary>Gets or sets the called numbers inbound calls may be for; empty accepts any.</summary>
    public List<string> InboundNumbers { get; set; } = [];

    /// <summary>Gets or sets the caller numbers allowed to call; empty allows any.</summary>
    public List<string> AllowedCallers { get; set; } = [];

    /// <summary>Gets or sets the credentials inbound calls must prove with digest authentication.</summary>
    public SipCredentialSettings? Authentication { get; set; }

    /// <summary>Gets or sets whether the trunk's P-Asserted-Identity is trusted. Default false.</summary>
    public string? TrustIdentity { get; set; }

    /// <summary>Gets or sets the registrar to register at, as a SIP URI such as <c>sip:pbx.example.com</c>.</summary>
    public string? Registrar { get; set; }

    /// <summary>Gets or sets the address of record to register, as a SIP URI. Default <c>sip:{UserName}@{registrar host}</c>.</summary>
    public string? AddressOfRecord { get; set; }

    /// <summary>Gets or sets the requested registration lifetime. Default 00:10:00.</summary>
    public string? RegistrationExpires { get; set; }

    /// <summary>Gets or sets the country code of national numbers written without one, such as <c>1</c>.</summary>
    public string? DefaultCountryCode { get; set; }

    /// <summary>Gets or sets the trunk's own media, over the endpoint's (or the preset's) media.</summary>
    public SipMediaSettings? Media { get; set; }

    /// <summary>Gets or sets OPTIONS pings to the trunk's address, reported by the endpoint's health check.</summary>
    public SipOptionsPingSettings? OptionsPing { get; set; }
}

/// <summary>Digest credentials.</summary>
public sealed class SipCredentialSettings
{
    /// <summary>Gets or sets the user name.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the password. A secret.</summary>
    public string? Password { get; set; }

    /// <summary>Gets or sets the realm.</summary>
    public string? Realm { get; set; }
}

/// <summary>OPTIONS pings to a trunk: a trunk that stops answering makes the endpoint's health check Degraded.</summary>
public sealed class SipOptionsPingSettings
{
    /// <summary>Gets or sets whether pings are sent. Default true when the section is present.</summary>
    public string? Enabled { get; set; }

    /// <summary>Gets or sets the time between pings. Default 00:00:30.</summary>
    public string? Interval { get; set; }

    /// <summary>Gets or sets how long a ping waits for its answer. Default 00:00:05.</summary>
    public string? Timeout { get; set; }

    /// <summary>Gets or sets how many failed pings in a row mark the trunk down. Default 3.</summary>
    public string? FailureThreshold { get; set; }

    /// <summary>Gets or sets how many answered pings in a row mark it up again. Default 1.</summary>
    public string? RecoveryThreshold { get; set; }
}
