#nullable enable

using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Rtp;
using HPD.Media.Sdes;

namespace HPD.Calls.Sip;

/// <summary>
/// Configures the media of one SIP call: what <see cref="SipSdpNegotiator"/> offers and accepts, and how
/// <see cref="SipRtpMedia"/> runs the negotiated RTP transport and audio pipeline.
/// </summary>
/// <remarks>
/// The defaults fit PBXs, carrier trunks, and SIP phones: G.711 µ-law and A-law, RFC 4733 telephone events
/// on payload type 101, 20 ms packets, a single answered codec, separate RTCP on the RTP port + 1 (rtcp-mux
/// answered when offered), plain RTP with SDES-SRTP off, symmetric RTP latching, a media timeout, and encoded silence
/// while the application writes no audio. The options are immutable and safe to share between calls.
/// </remarks>
public sealed record SipMediaOptions
{
    /// <summary>
    /// Gets the codecs to offer and accept, in preference order. A codec whose
    /// <see cref="RtpAudioCodec.IsAvailable"/> returns false is left out when a description is written. The
    /// default is G.711 µ-law (payload type 0) then A-law (payload type 8).
    /// </summary>
    public IReadOnlyList<RtpAudioCodec> Codecs { get; init; } = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()];

    /// <summary>Gets how the audio sent is encoded, for a codec that has modes and rates, such as Opus. A call passes <see cref="HPD.Calls.CallAudioOptions.Encoding"/>.</summary>
    public AudioEncodingOptions Encoding { get; init; } = new();

    /// <summary>
    /// Gets a value indicating whether RFC 4733 telephone events are offered and accepted. The default is true:
    /// offers list <c>telephone-event/8000</c> with <c>a=fmtp:101 0-15</c>.
    /// </summary>
    public bool TelephoneEvents { get; init; } = true;

    /// <summary>
    /// Gets the payload type offered for <c>telephone-event/8000</c>, a dynamic payload type from 96 to 127. The
    /// default is 101, the number Asterisk, FreeSWITCH, and most SIP phones use. Telephone events at the clock
    /// rate of another offered codec take the first free dynamic payload type.
    /// </summary>
    public byte TelephoneEventPayloadType { get; init; } = 101;

    /// <summary>
    /// Gets a value indicating whether RFC 3389 comfort noise is offered (<c>CN/8000</c> on payload type 13).
    /// The default is false; received comfort noise is rendered whenever the peer's offer or answer lists it.
    /// </summary>
    public bool ComfortNoise { get; init; }

    /// <summary>
    /// Gets the packet time written as <c>a=ptime</c>: how long the packets this side receives should be. A
    /// multiple of 10 ms from 10 to 200 ms. The default is 20 ms. Outbound packets follow the peer's
    /// <c>a=ptime</c> instead (RFC 3264 section 5.1), or this value when the peer states none.
    /// </summary>
    public TimeSpan PacketTime { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// Gets the longest packet time this side accepts, written as <c>a=maxptime</c>, or null to write none. When
    /// set, it is at least <see cref="PacketTime"/> and at most 200 ms.
    /// </summary>
    public TimeSpan? MaxPacketTime { get; init; }

    /// <summary>
    /// Gets a value indicating whether an answer keeps only the first matching codec plus the telephone-event
    /// and comfort-noise formats at its clock rate (pjmedia <c>answer_with_multiple_codecs</c> off). The default
    /// is true: PBXs and trunks then never switch codecs mid-call.
    /// </summary>
    public bool AnswerWithSingleCodec { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether an answer picks codecs in the offer's preference order instead of
    /// <see cref="Codecs"/> order. The default is false.
    /// </summary>
    public bool PreferRemoteCodecOrder { get; init; }

    /// <summary>
    /// Gets a value indicating whether offers carry <c>a=rtcp-mux</c> (RFC 5761). The default is false: classic
    /// SIP equipment expects RTCP on the RTP port + 1, which stays reserved until the answer says which is used.
    /// </summary>
    public bool OfferRtcpMux { get; init; }

    /// <summary>
    /// Gets a value indicating whether an offer's <c>a=rtcp-mux</c> is accepted. The default is true; the
    /// separate RTCP socket is then closed.
    /// </summary>
    public bool AcceptRtcpMux { get; init; } = true;

    /// <summary>
    /// Gets how media is keyed with SDES (RFC 4568). The default is <see cref="SdesMode.Off"/>: plain RTP, which
    /// every PBX and trunk accepts. <see cref="SdesMode.BestEffort"/> adds <c>a=crypto</c> lines to an
    /// <c>RTP/AVP</c> offer, which some peers (stock FreeSWITCH) refuse with 488. SDES keys travel in the SDP,
    /// so they are confidential only when the SIP signaling runs over TLS; <see cref="SdesMode.Required"/> is
    /// meaningful only then.
    /// </summary>
    public SdesMode Sdes { get; init; } = SdesMode.Off;

    /// <summary>
    /// Gets the suites offered, one <c>a=crypto</c> line each, tagged 1 to N in this order. The default is
    /// <c>AES_CM_128_HMAC_SHA1_80</c>, <c>AES_256_CM_HMAC_SHA1_80</c>, <c>AES_CM_128_HMAC_SHA1_32</c>.
    /// </summary>
    public IReadOnlyList<SdesCryptoSuite> CryptoSuites { get; init; } =
        [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32];

    /// <summary>
    /// Gets the suites accepted in a peer's offer. The answer takes the first offered line whose suite is in
    /// this list and whose key and session parameters are usable. The default is every suite this library
    /// implements: the offered three plus AES-192 and AEAD AES-128/256-GCM.
    /// </summary>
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

    /// <summary>Gets how this side puts the peer on hold in a re-offer. The default is <see cref="SipHoldStyle.SendOnly"/>.</summary>
    public SipHoldStyle HoldStyle { get; init; } = SipHoldStyle.SendOnly;

    /// <summary>Gets the user name of the <c>o=</c> line, a token without whitespace. The default is <c>-</c>.</summary>
    public string OriginUserName { get; init; } = "-";

    /// <summary>Gets the session name of the <c>s=</c> line. The default is <c>HPD</c>.</summary>
    public string SessionName { get; init; } = "HPD";

    /// <summary>
    /// Gets symmetric RTP latching, or null to send to the signaled address only. The default is
    /// <see cref="RtpLatchingMode.Follow"/> with pjmedia-style probation, SRTP authentication, and SSRC checks:
    /// media then reaches peers behind NATs that rewrite the signaled address.
    /// </summary>
    public RtpLatchingOptions? Latching { get; init; } = new();

    /// <summary>
    /// Gets the media timeout, or null for none. The default waits 30 s for the first packet and 15 s between
    /// packets, suspended while this side does not receive.
    /// </summary>
    public RtpInactivityOptions? Inactivity { get; init; } = new();

    /// <summary>
    /// Gets what is sent while the application writes no audio. The default is <see cref="RtpIdleFill.Silence"/>:
    /// PBX RTP timeouts and NAT bindings expect continuous RTP. <see cref="RtpIdleFill.ComfortNoise"/> needs
    /// <see cref="ComfortNoise"/>.
    /// </summary>
    public RtpIdleFill IdleFill { get; init; } = RtpIdleFill.Silence;

    /// <summary>Gets how DTMF is sent and received. The default sends RFC 4733 events when negotiated, else in-band tones on G.711.</summary>
    public RtpDtmfOptions Dtmf { get; init; } = new();

    /// <summary>Gets the jitter buffer for inbound audio, or null (the default) to decode each packet as it arrives.</summary>
    public RtpJitterBufferOptions? JitterBuffer { get; init; }

    /// <summary>
    /// Gets how outbound audio is paced, or null to send each frame as it is written. On by default: audio written
    /// faster than real time goes out one packet time apart.
    /// </summary>
    public AudioSendScheduling? Scheduling { get; init; } = new();

    /// <summary>Gets the mean RTCP report interval. The default is 5 s.</summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the resolver for a host name in a <c>c=</c> line or <c>a=rtcp</c> attribute, or null for
    /// <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>. The first address of the line's
    /// address family is used.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<IPAddress[]>>? ResolveHost { get; init; }

    /// <summary>Gets the clock behind latching windows, the media timeout, and DTMF timing. The default is <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Checks every option up front; the exception names the option.</summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");
        if (Codecs.Count == 0)
        {
            throw new ArgumentException("At least one codec is required.", "options.Codecs");
        }

        var payloadTypes = new HashSet<byte>();
        foreach (RtpAudioCodec? codec in Codecs)
        {
            if (codec is null)
            {
                throw new ArgumentException("A codec is null.", "options.Codecs");
            }

            byte payloadType = codec.RtpMap.PayloadType;
            if (payloadType > 127 || string.IsNullOrWhiteSpace(codec.RtpMap.EncodingName) || codec.RtpMap.ClockRate <= 0)
            {
                throw new ArgumentException($"The codec {codec.RtpMap.EncodingName} has an invalid rtpmap.", "options.Codecs");
            }

            if (IsAuxiliary(codec.RtpMap.EncodingName))
            {
                throw new ArgumentException(
                    $"{codec.RtpMap.EncodingName} is not a codec; use TelephoneEvents and ComfortNoise.", "options.Codecs");
            }

            if (!payloadTypes.Add(payloadType))
            {
                throw new ArgumentException($"Two codecs use payload type {payloadType}.", "options.Codecs");
            }
        }

        if (TelephoneEventPayloadType is < 96 or > 127)
        {
            throw new ArgumentOutOfRangeException("options.TelephoneEventPayloadType", TelephoneEventPayloadType, "The telephone-event payload type must be dynamic (96-127).");
        }

        if (TelephoneEvents && payloadTypes.Contains(TelephoneEventPayloadType))
        {
            throw new ArgumentException($"A codec uses the telephone-event payload type {TelephoneEventPayloadType}.", "options.TelephoneEventPayloadType");
        }

        if (ComfortNoise && payloadTypes.Contains(SipSdpNegotiator.ComfortNoisePayloadType))
        {
            throw new ArgumentException("A codec uses payload type 13, the static comfort-noise payload type.", "options.Codecs");
        }

        if (!IsValidPacketTime(PacketTime))
        {
            throw new ArgumentOutOfRangeException("options.PacketTime", PacketTime, "The packet time must be a multiple of 10 ms from 10 to 200 ms.");
        }

        if (MaxPacketTime is { } maxPacketTime &&
            (maxPacketTime < PacketTime || maxPacketTime > TimeSpan.FromMilliseconds(200) || maxPacketTime.Ticks % TimeSpan.TicksPerMillisecond != 0))
        {
            throw new ArgumentOutOfRangeException("options.MaxPacketTime", maxPacketTime, "The maximum packet time must be whole milliseconds from the packet time to 200 ms.");
        }

        if (!Enum.IsDefined(Sdes))
        {
            throw new ArgumentOutOfRangeException("options.Sdes", Sdes, "The SDES mode is not defined.");
        }

        ValidateSuites(CryptoSuites, "options.CryptoSuites", requireAny: Sdes != SdesMode.Off);
        ValidateSuites(AcceptedCryptoSuites, "options.AcceptedCryptoSuites", requireAny: Sdes != SdesMode.Off);

        if (!Enum.IsDefined(HoldStyle))
        {
            throw new ArgumentOutOfRangeException("options.HoldStyle", HoldStyle, "The hold style is not defined.");
        }

        if (string.IsNullOrEmpty(OriginUserName) || OriginUserName.AsSpan().ContainsAny(" \t\r\n"))
        {
            throw new ArgumentException("The origin user name must be a non-empty token without whitespace.", "options.OriginUserName");
        }

        if (string.IsNullOrWhiteSpace(SessionName) || SessionName.AsSpan().ContainsAny('\r', '\n'))
        {
            throw new ArgumentException("The session name must be non-empty text without line breaks.", "options.SessionName");
        }

        if (Latching is { } latching && !Enum.IsDefined(latching.Mode))
        {
            throw new ArgumentOutOfRangeException("options.Latching.Mode", latching.Mode, "The latching mode is not defined.");
        }

        if (!Enum.IsDefined(IdleFill))
        {
            throw new ArgumentOutOfRangeException("options.IdleFill", IdleFill, "The idle fill is not defined.");
        }

        if (IdleFill == RtpIdleFill.ComfortNoise && !ComfortNoise)
        {
            throw new ArgumentException("Comfort-noise idle fill needs ComfortNoise, so that comfort noise is negotiated.", "options.IdleFill");
        }

        ArgumentNullException.ThrowIfNull(Dtmf, "options.Dtmf");
        if (!Enum.IsDefined(Dtmf.Mode))
        {
            throw new ArgumentOutOfRangeException("options.Dtmf.Mode", Dtmf.Mode, "The DTMF mode is not defined.");
        }

        if (Scheduling is { } scheduling && scheduling.MaxQueuedDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options.Scheduling.MaxQueuedDuration", scheduling.MaxQueuedDuration, "The queued duration must be positive.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RtcpInterval, TimeSpan.Zero, "options.RtcpInterval");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
    }

    internal static bool IsValidPacketTime(TimeSpan packetTime) =>
        packetTime >= TimeSpan.FromMilliseconds(10) &&
        packetTime <= TimeSpan.FromMilliseconds(200) &&
        packetTime.Ticks % TimeSpan.FromMilliseconds(10).Ticks == 0;

    internal static bool IsAuxiliary(string encodingName) =>
        encodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase) ||
        encodingName.Equals("CN", StringComparison.OrdinalIgnoreCase) ||
        encodingName.Equals("red", StringComparison.OrdinalIgnoreCase);

    private static void ValidateSuites(IReadOnlyList<SdesCryptoSuite>? suites, string name, bool requireAny)
    {
        ArgumentNullException.ThrowIfNull(suites, name);
        if (requireAny && suites.Count == 0)
        {
            throw new ArgumentException("At least one crypto suite is required while SDES is on.", name);
        }

        for (int i = 0; i < suites.Count; i++)
        {
            if (!Enum.IsDefined(suites[i]))
            {
                throw new ArgumentOutOfRangeException(name, suites[i], "The crypto suite is not defined.");
            }

            for (int j = 0; j < i; j++)
            {
                if (suites[j] == suites[i])
                {
                    throw new ArgumentException($"The crypto suite {suites[i]} is listed twice.", name);
                }
            }
        }
    }
}
