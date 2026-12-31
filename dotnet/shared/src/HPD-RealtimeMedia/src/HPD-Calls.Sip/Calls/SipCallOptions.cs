#nullable enable

using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdes;

namespace HPD.Calls.Sip;

/// <summary>
/// Options of a <see cref="SipCall"/>: the shared RTP call options (codecs, bind address, ports, advertised address,
/// jitter buffer, scheduling, DTMF) plus the SIP media policy: encryption, hold style, packet time, latching, media timeout,
/// idle fill, redirects, SIP INFO DTMF, and the longest call.
/// </summary>
/// <remarks>
/// <para>
/// The defaults fit SIP trunks and PBXs: G.711 µ-law then A-law, RFC 4733 telephone events on payload type 101, 20 ms
/// packets, one answered codec, plain RTP (<see cref="SipMediaEncryption.Off"/>), symmetric RTP latching, a media timeout
/// (30 s for the first packet, 15 s between packets, suspended while the call is on hold), encoded silence while the
/// application writes no audio, redirects followed, and SIP INFO digits received.
/// </para>
/// <para>
/// The call derives the low-level <see cref="SipMediaOptions"/> of its negotiator and media from these options; the options
/// are immutable and safe to share between calls. A trunk may override them for its calls (<see cref="SipTrunk.Media"/>).
/// </para>
/// </remarks>
public sealed record SipCallOptions : RtpCallOptions
{
    /// <summary>Initializes the options with the SIP defaults: G.711 µ-law (payload type 0) then A-law (payload type 8).</summary>
    public SipCallOptions()
    {
        Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()];
    }

    /// <summary>Gets how media is encrypted. The default is <see cref="SipMediaEncryption.Off"/>: plain RTP, which every trunk and PBX accepts.</summary>
    public SipMediaEncryption Encryption { get; init; } = SipMediaEncryption.Off;

    /// <summary>
    /// Gets a value indicating whether SDES keys may travel over signaling that is not TLS (UDP or TCP). The default is
    /// false: with <see cref="SipMediaEncryption.BestEffort"/> such a call uses plain RTP, with
    /// <see cref="SipMediaEncryption.Required"/> it fails with <c>not_acceptable</c> before anything is sent, and an
    /// incoming <c>RTP/AVP</c> offer with keys is answered without them (an <c>RTP/SAVP</c>-only offer gets 488). Set it
    /// only where the signaling path is private.
    /// </summary>
    public bool AllowKeysOverInsecureSignaling { get; init; }

    /// <summary>
    /// Gets the suites offered, one <c>a=crypto</c> line each, in this order. The default is <c>AES_CM_128_HMAC_SHA1_80</c>,
    /// <c>AES_256_CM_HMAC_SHA1_80</c>, <c>AES_CM_128_HMAC_SHA1_32</c>.
    /// </summary>
    public IReadOnlyList<SdesCryptoSuite> CryptoSuites { get; init; } =
        [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32];

    /// <summary>Gets the suites accepted in a peer's offer. The default is every suite this library implements.</summary>
    public IReadOnlyList<SdesCryptoSuite> AcceptedCryptoSuites { get; init; } =
    [
        SdesCryptoSuite.AesCm128HmacSha1_80,
        SdesCryptoSuite.AesCm128HmacSha1_32,
        SdesCryptoSuite.Aes192CmHmacSha1_80,
        SdesCryptoSuite.Aes192CmHmacSha1_32,
        SdesCryptoSuite.Aes256CmHmacSha1_80,
        SdesCryptoSuite.Aes256CmHmacSha1_32,
        SdesCryptoSuite.AeadAes128Gcm,
        SdesCryptoSuite.AeadAes256Gcm
    ];

    /// <summary>
    /// Gets how <see cref="SipCall.HoldAsync"/> holds the peer. The default is <see cref="SipHoldStyle.SendOnly"/>;
    /// <see cref="SipHoldStyle.Inactive"/> stops media both ways, and <see cref="SipHoldStyle.LegacyZeroAddress"/> adds
    /// <c>c=0.0.0.0</c> for RFC 2543 peers. A peer that already holds this side is held with <c>inactive</c> whatever the style.
    /// </summary>
    public SipHoldStyle HoldStyle { get; init; } = SipHoldStyle.SendOnly;

    /// <summary>Gets the packet time this side asks to receive (<c>a=ptime</c>): a multiple of 10 ms from 10 to 200 ms. The default is 20 ms.</summary>
    public TimeSpan PacketTime { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Gets the longest packet time this side accepts (<c>a=maxptime</c>), or null to state none.</summary>
    public TimeSpan? MaxPacketTime { get; init; }

    /// <summary>Gets the payload type offered for <c>telephone-event/8000</c>, from 96 to 127. The default is 101; a peer's own number is accepted.</summary>
    public byte TelephoneEventPayloadType { get; init; } = 101;

    /// <summary>Gets a value indicating whether RFC 3389 comfort noise is offered. The default is false.</summary>
    public bool ComfortNoise { get; init; }

    /// <summary>Gets a value indicating whether an answer keeps one codec (plus telephone-event and comfort noise). The default is true.</summary>
    public bool AnswerWithSingleCodec { get; init; } = true;

    /// <summary>Gets a value indicating whether an answer follows the offer's codec order instead of <see cref="RtpCallOptions.Codecs"/> order. The default is false.</summary>
    public bool PreferRemoteCodecOrder { get; init; }

    /// <summary>Gets a value indicating whether offers carry <c>a=rtcp-mux</c>. The default is false: SIP equipment expects RTCP on the RTP port + 1.</summary>
    public bool OfferRtcpMux { get; init; }

    /// <summary>Gets a value indicating whether an offered <c>a=rtcp-mux</c> is accepted. The default is true.</summary>
    public bool AcceptRtcpMux { get; init; } = true;

    /// <summary>Gets symmetric RTP latching, or null to send only to the signaled address. On by default (<see cref="RtpLatchingMode.Follow"/>).</summary>
    public RtpLatchingOptions? Latching { get; init; } = new();

    /// <summary>
    /// Gets the media timeout, or null for none. On by default for SIP: 30 s for the first packet and 15 s between packets.
    /// It is suspended while either side holds the call. When it expires the call ends with BYE
    /// <c>Reason: Q.850;cause=102</c> and fails with <c>media_timeout</c>.
    /// </summary>
    public RtpInactivityOptions? Inactivity { get; init; } = new();

    /// <summary>Gets what is sent while the application writes no audio. The default is <see cref="RtpIdleFill.Silence"/>, which keeps NAT bindings and PBX RTP timers alive.</summary>
    public RtpIdleFill IdleFill { get; init; } = RtpIdleFill.Silence;

    /// <summary>Gets a value indicating whether an outbound call follows <c>sip:</c>/<c>sips:</c> redirects (3xx), up to three. The default is true.</summary>
    public bool FollowRedirects { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether digits in SIP INFO requests (<c>application/dtmf-relay</c>, <c>application/dtmf</c>) are
    /// received and published with <see cref="HPD.Calls.DtmfSource.SipInfo"/>. The default is true. A digit that also
    /// arrives as an RFC 4733 event within 150 ms is delivered once. With false, INFO is answered 405.
    /// </summary>
    public bool ReceiveInfoDtmf { get; init; } = true;

    /// <summary>
    /// Gets the longest a connected call may last, or null for no limit. On expiry the call ends with BYE
    /// <c>Reason: Q.850;cause=16;text="max duration"</c> and <see cref="HPD.Calls.CallEnd.HungUp"/>.
    /// </summary>
    public TimeSpan? MaxCallDuration { get; init; }

    /// <summary>Gets the clock behind the call's timers, latching, the media timeout, and DTMF timing. The default is <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Checks every option and throws on the first problem; the exception names the option.</summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Audio, "options.Audio");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Audio.InboundFrameCapacity, "options.Audio.InboundFrameCapacity");
        ArgumentNullException.ThrowIfNull(BindAddress, "options.BindAddress");
        if (BindAddress.AddressFamily is not (System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("The bind address must be an IPv4 or IPv6 address.", "options.BindAddress");
        }

        if (AdvertisedAddress is { } advertised &&
            (advertised.AddressFamily != BindAddress.AddressFamily || advertised.Equals(System.Net.IPAddress.Any) || advertised.Equals(System.Net.IPAddress.IPv6Any)))
        {
            throw new ArgumentException("The advertised address must be a unicast address of the bind address's family; 0.0.0.0 and :: never go into SDP.", "options.AdvertisedAddress");
        }

        if (Ports is { } ports && (ports.First + (ports.First & 1)) + 1 > ports.Last)
        {
            throw new ArgumentException($"The port range {ports} holds no even/odd RTP/RTCP port pair.", "options.Ports");
        }

        if (!Enum.IsDefined(Encryption))
        {
            throw new ArgumentOutOfRangeException("options.Encryption", Encryption, "The encryption mode is not defined.");
        }

        if (MaxCallDuration is { } max && max <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options.MaxCallDuration", max, "The longest call must be positive.");
        }

        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");

        // The negotiator and media checks: codecs, payload types, packet times, suites, hold style, latching, idle fill,
        // DTMF mode, scheduling, RTCP interval.
        ToMediaOptions(Encryption == SipMediaEncryption.Off ? SdesMode.Off : SdesMode.BestEffort).Validate();
        if (Encryption != SipMediaEncryption.Off)
        {
            ToMediaOptions(SdesMode.Required).Validate();
        }
    }

    /// <summary>Derives the low-level media options of the call's negotiator and media.</summary>
    /// <param name="sdes">The SDES mode the call's encryption policy resolved to for its signaling path.</param>
    internal SipMediaOptions ToMediaOptions(SdesMode sdes) => new()
    {
        Codecs = Codecs,
        Encoding = Audio.Encoding,
        TelephoneEvents = TelephoneEvents,
        TelephoneEventPayloadType = TelephoneEventPayloadType,
        ComfortNoise = ComfortNoise,
        PacketTime = PacketTime,
        MaxPacketTime = MaxPacketTime,
        AnswerWithSingleCodec = AnswerWithSingleCodec,
        PreferRemoteCodecOrder = PreferRemoteCodecOrder,
        OfferRtcpMux = OfferRtcpMux,
        AcceptRtcpMux = AcceptRtcpMux,
        Sdes = sdes,
        CryptoSuites = CryptoSuites,
        AcceptedCryptoSuites = AcceptedCryptoSuites,
        HoldStyle = HoldStyle,
        Latching = Latching,
        Inactivity = Inactivity,
        IdleFill = IdleFill,
        Dtmf = Dtmf,
        JitterBuffer = JitterBuffer,
        Scheduling = Scheduling,
        RtcpInterval = RtcpInterval,
        TimeProvider = TimeProvider
    };

    /// <summary>
    /// Resolves the encryption policy for a signaling path (design section 7.1, following pjsua's
    /// <c>srtp_secure_signaling</c>, <c>pjsua_media.c:2325-2331</c>): keys only over TLS unless
    /// <see cref="AllowKeysOverInsecureSignaling"/>.
    /// </summary>
    /// <param name="secureSignaling">Whether the call's signaling runs over TLS.</param>
    /// <param name="refusesEverything">True when the policy needs keys the path may not carry: the call cannot proceed.</param>
    internal SdesMode ResolveSdes(bool secureSignaling, out bool refusesEverything)
    {
        refusesEverything = false;
        if (Encryption == SipMediaEncryption.Off)
        {
            return SdesMode.Off;
        }

        if (!secureSignaling && !AllowKeysOverInsecureSignaling)
        {
            refusesEverything = Encryption == SipMediaEncryption.Required;
            return SdesMode.Off;
        }

        return Encryption == SipMediaEncryption.Required ? SdesMode.Required : SdesMode.BestEffort;
    }
}
