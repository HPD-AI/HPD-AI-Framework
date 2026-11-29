#nullable enable

namespace HPD.Audio.Sip;

/// <summary>
/// Selects how a SIP call keys its media with SDES (RFC 4568 <c>a=crypto</c>). SDES keys travel in
/// the SDP body, so they are confidential only when the SIP signaling runs over TLS.
/// </summary>
public enum SdesMode
{
    /// <summary>Media is plain RTP: offers use <c>RTP/AVP</c> without <c>a=crypto</c>, and offered keys are ignored.</summary>
    Off = 0,

    /// <summary>
    /// Offers use <c>RTP/AVP</c> with <c>a=crypto</c> lines; media is SRTP when the peer answers with a usable
    /// key and plain RTP when it answers without one. Offers on <c>RTP/SAVP</c> are answered with SRTP.
    /// </summary>
    BestEffort = 1,

    /// <summary>Offers use <c>RTP/SAVP</c>; a peer that offers or answers without a usable key fails negotiation.</summary>
    Required = 2
}

/// <summary>Selects how a SIP call puts the remote party on hold when it re-offers its media.</summary>
public enum SipHoldStyle
{
    /// <summary>A <c>sendonly</c> re-offer with the real connection address (RFC 3264 section 8.4).</summary>
    SendOnly = 0,

    /// <summary>A <c>sendonly</c> re-offer with <c>c=IN IP4 0.0.0.0</c>, for peers that only understand the RFC 2543 form.</summary>
    LegacyZeroAddress = 1,

    /// <summary>An <c>inactive</c> re-offer with the real connection address: neither side sends while held (RFC 3264 section 8.4).</summary>
    Inactive = 2
}

/// <summary>Classifies why a SIP SDP offer or answer could not be used.</summary>
public enum SipSdpFailure
{
    /// <summary>The SDP body does not parse.</summary>
    Malformed = 0,

    /// <summary>The description has no audio stream that can be accepted.</summary>
    NoAudio = 1,

    /// <summary>The audio stream shares no codec with the local configuration.</summary>
    NoCommonCodec = 2,

    /// <summary>SDES is required, and the peer offered or answered without <c>a=crypto</c>.</summary>
    CryptoRequired = 3,

    /// <summary>The peer's <c>a=crypto</c> lines name no suite, key, or session parameter set that can be used.</summary>
    CryptoUnusable = 4,

    /// <summary>The answer does not match the offer: different m-lines, or a crypto tag or suite that was not offered.</summary>
    AnswerMismatch = 5,

    /// <summary>The audio stream uses a transport this profile does not run, such as DTLS-SRTP or multicast.</summary>
    UnsupportedTransport = 6
}
